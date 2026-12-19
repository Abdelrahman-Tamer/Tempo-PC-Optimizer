using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Tempo.Services.Optimization.Debloat
{
    public sealed record InstalledAppx(
        string Name,
        string PackageFullName,
        string Version,
        bool IsFramework,
        string SignatureKind,
        bool NonRemovable);

    /// <summary>PowerShell seam. The script is always a fixed
    /// constant from this module; the package name travels via an
    /// environment variable, never string interpolation, and the
    /// executable path is fixed under System32 (never PATH).</summary>
    public interface IPowerShellRunner
    {
        Task<(int ExitCode, string Output, string Error)> RunAsync(
            string script, string? packageName,
            CancellationToken ct = default);
    }

    public interface IAppxStore
    {
        Task<IReadOnlyList<InstalledAppx>> ListAsync(
            CancellationToken ct = default);
        Task RemoveAsync(string packageName,
            CancellationToken ct = default);
    }

    /// <summary>
    /// Closed allowlist of consumer Appx packages (Slice 6).
    /// Removal is current-user only, never provisioned, and
    /// honestly irreversible: the ledger keeps the package
    /// identity and reinstall goes through the Store (internet
    /// required). Store, Edge/WebView2, framework, resource, and
    /// system packages can never appear here, and Xbox packages
    /// are not debloated at all in this slice.
    /// </summary>
    public static class DebloatCatalog
    {
        public static readonly IReadOnlyList<string> PackageNames
            = new[]
            {
                "Microsoft.BingNews",
                "Microsoft.BingWeather",
                "Microsoft.GetHelp",
                "Microsoft.Getstarted",
                "Microsoft.MicrosoftSolitaireCollection",
                "Microsoft.WindowsFeedbackHub",
                "Clipchamp.Clipchamp",
                "Microsoft.WindowsMaps",
                "Microsoft.Todos",
                "Microsoft.SkypeApp",
                "Microsoft.MixedReality.Portal",
                "Microsoft.WindowsSoundRecorder"
            };

        private static readonly HashSet<string> Allowed
            = new HashSet<string>(PackageNames, StringComparer.Ordinal);

        private static readonly Regex NamePattern = new Regex(
            "^[A-Za-z0-9]+(\\.[A-Za-z0-9]+)+$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static bool IsAllowedName(string? name)
            => name != null && Allowed.Contains(name)
               && NamePattern.IsMatch(name);

        public static bool IsEligible(InstalledAppx package)
            => IsAllowedName(package.Name)
               && !package.IsFramework
               && !package.NonRemovable
               && !string.Equals(package.SignatureKind, "System",
                   StringComparison.OrdinalIgnoreCase);
    }

    public sealed class WindowsPowerShellRunner : IPowerShellRunner
    {
        public static string PowerShellPath => Path.Combine(
            Environment.SystemDirectory,
            @"WindowsPowerShell\v1.0\powershell.exe");

        public async Task<(int ExitCode, string Output, string Error)>
            RunAsync(string script, string? packageName,
                CancellationToken ct = default)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = PowerShellPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add(script);
            if (packageName != null)
                startInfo.Environment["TEMPO_APPX_NAME"] = packageName;
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException(
                    "PowerShell did not start.");
            // Both streams drain in parallel: sequential reads can
            // deadlock on a full pipe buffer (Slice 4 DISM lesson).
            var outputTask = process.StandardOutput.ReadToEndAsync(ct);
            var errorTask = process.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource
                .CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            try
            {
                await process.WaitForExitAsync(timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                }
                throw;
            }
            string output = await outputTask.ConfigureAwait(false);
            string error = await errorTask.ConfigureAwait(false);
            return (process.ExitCode, output, error);
        }
    }

    public sealed class WindowsAppxStore : IAppxStore
    {
        internal const string ListScript =
            "Get-AppxPackage | Select-Object Name, PackageFullName, "
            + "@{Name='Version';Expression={$_.Version.ToString()}}, "
            + "IsFramework, "
            + "@{Name='SignatureKind';Expression="
            + "{$_.SignatureKind.ToString()}}, NonRemovable "
            + "| ConvertTo-Json -Compress";

        internal const string RemoveScript =
            "$name = $env:TEMPO_APPX_NAME; "
            + "$pkg = Get-AppxPackage -Name $name; "
            + "if ($null -eq $pkg) { throw 'Package not found.' }; "
            + "$pkg | Remove-AppxPackage -ErrorAction Stop";

        private readonly IPowerShellRunner _runner;

        public WindowsAppxStore(IPowerShellRunner? runner = null)
            => _runner = runner ?? new WindowsPowerShellRunner();

        public async Task<IReadOnlyList<InstalledAppx>> ListAsync(
            CancellationToken ct = default)
        {
            var (exit, output, error) = await _runner.RunAsync(
                ListScript, null, ct).ConfigureAwait(false);
            if (exit != 0)
            {
                throw new InvalidOperationException(
                    "Appx scan failed: " + Trim(error));
            }
            return ParseList(output);
        }

        public async Task RemoveAsync(string packageName,
            CancellationToken ct = default)
        {
            if (!DebloatCatalog.IsAllowedName(packageName))
            {
                throw new InvalidOperationException(
                    "Package is not on the closed allowlist: "
                    + packageName);
            }
            var (exit, _, error) = await _runner.RunAsync(
                RemoveScript, packageName, ct).ConfigureAwait(false);
            if (exit != 0)
            {
                throw new InvalidOperationException(
                    "Appx removal failed for " + packageName + ": "
                    + Trim(error));
            }
        }

        internal static IReadOnlyList<InstalledAppx> ParseList(
            string json)
        {
            var packages = new List<InstalledAppx>();
            if (string.IsNullOrWhiteSpace(json))
                return packages;
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                Add(root, packages);
            }
            else if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in root.EnumerateArray())
                    Add(element, packages);
            }
            return packages;
        }

        private static void Add(JsonElement element,
            List<InstalledAppx> packages)
        {
            string Text(string property)
                => element.TryGetProperty(property, out var value)
                   && value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? string.Empty
                    : string.Empty;
            bool Flag(string property)
                => element.TryGetProperty(property, out var value)
                   && value.ValueKind == JsonValueKind.True;
            string name = Text("Name");
            if (name.Length == 0)
                return;
            packages.Add(new InstalledAppx(name,
                Text("PackageFullName"), Text("Version"),
                Flag("IsFramework"), Text("SignatureKind"),
                Flag("NonRemovable")));
        }

        private static string Trim(string text)
            => text.Trim().Length <= 300
                ? text.Trim()
                : text.Trim().Substring(0, 300);
    }

    /// <summary>Debloat execution with double verification: the
    /// package must be installed for the current user, on the
    /// closed allowlist, and not framework/system/non-removable —
    /// checked on a fresh scan immediately before removal, and
    /// absence is verified after.</summary>
    public sealed class DebloatExecutor
    {
        public const string ActionId = "debloat.appx.remove";

        private readonly IAppxStore _store;

        public DebloatExecutor(IAppxStore? store = null)
            => _store = store ?? new WindowsAppxStore();

        public async Task<IReadOnlyList<InstalledAppx>> ScanAsync(
            CancellationToken ct = default)
        {
            var installed = await _store.ListAsync(ct)
                .ConfigureAwait(false);
            return installed.Where(DebloatCatalog.IsEligible).ToList();
        }

        public async Task RemoveVerifiedAsync(string packageName,
            CancellationToken ct = default)
        {
            if (!DebloatCatalog.IsAllowedName(packageName))
            {
                throw new InvalidOperationException(
                    "Package is not on the closed allowlist: "
                    + packageName);
            }
            var fresh = await _store.ListAsync(ct)
                .ConfigureAwait(false);
            var package = fresh.FirstOrDefault(p =>
                string.Equals(p.Name, packageName,
                    StringComparison.Ordinal));
            if (package == null || !DebloatCatalog.IsEligible(package))
            {
                throw new InvalidOperationException(
                    "Package is not installed or not eligible: "
                    + packageName);
            }
            await _store.RemoveAsync(packageName, ct)
                .ConfigureAwait(false);
            var after = await _store.ListAsync(ct)
                .ConfigureAwait(false);
            if (after.Any(p => string.Equals(p.Name, packageName,
                    StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(
                    "Package is still installed after removal: "
                    + packageName);
            }
        }
    }
}
