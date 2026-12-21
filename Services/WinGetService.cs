using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Tempo.Services
{
    public sealed record WinGetPackageUpdate(
        string Name,
        string PackageId,
        string CurrentVersion,
        string AvailableVersion,
        string Source = "");

    /// <summary>
    /// Real WinGet CLI integration for checking and upgrading packages with
    /// explicit user consent, strict package ID validation, and graceful
    /// handling when winget.exe is not installed. Never uses --force or silent flags.
    /// </summary>
    public sealed class WinGetService
    {
        private static readonly Regex SafePackageIdRegex = new(
            @"^[A-Za-z0-9][A-Za-z0-9._+-]{0,127}$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan UpgradeTimeout = TimeSpan.FromMinutes(10);

        public static bool IsValidPackageId(string? packageId)
        {
            if (string.IsNullOrWhiteSpace(packageId))
                return false;

            string trimmed = packageId.Trim();
            if (!string.Equals(trimmed, packageId, StringComparison.Ordinal))
                return false;

            if (trimmed.Contains("..", StringComparison.Ordinal))
                return false;

            return SafePackageIdRegex.IsMatch(trimmed);
        }

        public static string? ResolveWinGetPath()
        {
            try
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrWhiteSpace(localAppData))
                {
                    string candidate = Path.Combine(localAppData, "Microsoft", "WindowsApps", "winget.exe");
                    if (File.Exists(candidate))
                        return candidate;
                }

                string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        string candidate = Path.Combine(dir.Trim(), "winget.exe");
                        if (File.Exists(candidate))
                            return candidate;
                    }
                    catch (ArgumentException) { }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }

            return null;
        }

        public async Task<(bool Available, string? Reason)> CheckAvailabilityAsync(CancellationToken ct = default)
        {
            string? exePath = ResolveWinGetPath();
            if (string.IsNullOrWhiteSpace(exePath))
                return (false, "winget.exe was not found on this PC. Install App Installer from Microsoft Store to use WinGet Hub.");

            try
            {
                var (exitCode, stdout, _) = await RunProcessAsync(
                    exePath,
                    new[] { "--version" },
                    TimeSpan.FromSeconds(10),
                    ct).ConfigureAwait(false);

                if (exitCode == 0 && !string.IsNullOrWhiteSpace(stdout))
                    return (true, null);

                return (false, "winget.exe is installed but did not respond properly.");
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or TimeoutException)
            {
                return (false, $"winget.exe is unavailable: {ex.Message}");
            }
        }

        public async Task<IReadOnlyList<WinGetPackageUpdate>> GetAvailableUpdatesAsync(CancellationToken ct = default)
        {
            string? exePath = ResolveWinGetPath();
            if (string.IsNullOrWhiteSpace(exePath))
                return Array.Empty<WinGetPackageUpdate>();

            var (exitCode, stdout, _) = await RunProcessAsync(
                exePath,
                new[] { "upgrade", "--accept-source-agreements", "--disable-interactivity" },
                ListTimeout,
                ct).ConfigureAwait(false);

            if (exitCode != 0 && string.IsNullOrWhiteSpace(stdout))
                return Array.Empty<WinGetPackageUpdate>();

            return ParseUpgradeOutput(stdout);
        }

        public async Task<(bool Succeeded, string Message)> UpgradePackageAsync(string packageId, CancellationToken ct = default)
        {
            if (!IsValidPackageId(packageId))
                return (false, "Rejected invalid package identifier.");

            string? exePath = ResolveWinGetPath();
            if (string.IsNullOrWhiteSpace(exePath))
                return (false, "winget.exe is not available.");

            // Explicit upgrade only: NEVER pass --force or --silent.
            var args = new[]
            {
                "upgrade",
                "--id", packageId,
                "--exact",
                "--accept-package-agreements",
                "--accept-source-agreements"
            };

            try
            {
                var (exitCode, stdout, stderr) = await RunProcessAsync(exePath, args, UpgradeTimeout, ct)
                    .ConfigureAwait(false);

                if (exitCode == 0)
                    return (true, $"Updated {packageId}.");

                string detail = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
                if (detail.Length > 200)
                    detail = detail.Substring(0, 200) + "...";

                return (false, string.IsNullOrWhiteSpace(detail)
                    ? $"WinGet exited with code {exitCode}."
                    : detail);
            }
            catch (TimeoutException)
            {
                return (false, $"Update for {packageId} timed out.");
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                return (false, $"Failed to start WinGet: {ex.Message}");
            }
        }

        public static IReadOnlyList<WinGetPackageUpdate> ParseUpgradeOutput(string? output)
        {
            var results = new List<WinGetPackageUpdate>();
            if (string.IsNullOrWhiteSpace(output))
                return results;

            string[] lines = output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            int separatorIndex = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.Length >= 10 && IsAllDashes(trimmed))
                {
                    separatorIndex = i;
                    break;
                }
            }

            if (separatorIndex < 1)
                return results;

            string headerLine = lines[separatorIndex - 1];
            int idStart = FindColumnStart(headerLine, new[] { "Id", "ID", "المعرف" });
            int verStart = FindColumnStart(headerLine, new[] { "Version", "الإصدار" });
            int availStart = FindColumnStart(headerLine, new[] { "Available", "المتوفر", "المتاح" });
            int srcStart = FindColumnStart(headerLine, new[] { "Source", "المصدر" });

            if (idStart <= 0 || verStart <= idStart || availStart <= verStart)
                return results;

            for (int i = separatorIndex + 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                // Stop at trailing summary lines (e.g. "5 upgrades available.")
                if (line.Length < verStart + 1)
                    break;

                string name = SliceColumn(line, 0, idStart);
                string id = SliceColumn(line, idStart, verStart);
                string current = SliceColumn(line, verStart, availStart);
                string available = srcStart > availStart ? SliceColumn(line, availStart, srcStart) : SliceColumn(line, availStart, line.Length);
                string source = srcStart > availStart ? SliceColumn(line, srcStart, line.Length) : string.Empty;

                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(available))
                    continue;

                if (!IsValidPackageId(id))
                    continue;

                results.Add(new WinGetPackageUpdate(
                    Name: string.IsNullOrWhiteSpace(name) ? id : name,
                    PackageId: id,
                    CurrentVersion: string.IsNullOrWhiteSpace(current) ? "—" : current,
                    AvailableVersion: available,
                    Source: source));
            }

            return results;
        }

        private static bool IsAllDashes(string value)
        {
            foreach (char c in value)
            {
                if (c != '-' && c != ' ')
                    return false;
            }
            return true;
        }

        private static int FindColumnStart(string header, string[] candidates)
        {
            foreach (string candidate in candidates)
            {
                int idx = header.IndexOf(candidate, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                    return idx;
            }
            return -1;
        }

        private static string SliceColumn(string line, int start, int end)
        {
            if (start >= line.Length) return string.Empty;
            int safeEnd = Math.Min(end, line.Length);
            if (safeEnd <= start) return string.Empty;
            return line.Substring(start, safeEnd - start).Trim();
        }

        private static async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessAsync(
            string exePath,
            IReadOnlyList<string> args,
            TimeSpan timeout,
            CancellationToken ct)
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            foreach (string arg in args)
                psi.ArgumentList.Add(arg);

            using var process = new Process { StartInfo = psi };
            if (!process.Start())
                throw new InvalidOperationException("Failed to launch winget.exe.");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            Task<string> outTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> errTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException($"Process '{exePath}' timed out after {timeout.TotalSeconds:F0}s.");
            }

            string stdout = await outTask.ConfigureAwait(false);
            string stderr = await errTask.ConfigureAwait(false);
            return (process.ExitCode, stdout, stderr);
        }
    }
}
