using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services.Optimization.Transactions;

namespace Tempo.Services.Optimization.WinGet
{
    public enum WingetOperationKind { Install, Upgrade, Uninstall }

    public sealed record CatalogApp(string Id, string Name,
        string Category, bool NeedsAdmin);

    public sealed record DiscoveredPackage(string Name, string Id,
        string Version, string AvailableVersion, string Source);

    public sealed record WingetOperation(WingetOperationKind Kind,
        string Id, string Name, string BeforeVersion,
        string AvailableVersion, bool NeedsAdmin);

    public sealed record WingetRunResult(int ExitCode,
        IReadOnlyList<string> Lines, bool TimedOut = false,
        bool Cancelled = false);

    public sealed record WingetOpResult(WingetOperation Operation,
        bool Success, string Status, int ExitCode);

    public sealed record WingetScan(bool Available, string Version,
        IReadOnlyList<DiscoveredPackage> Installed,
        IReadOnlyList<DiscoveredPackage> Upgrades);

    /// <summary>Exact package ID gate. Anything with shell
    /// metacharacters, spaces, a leading dash, or consecutive
    /// dots is rejected before it can reach an argument
    /// list.</summary>
    public static class WingetId
    {
        private static readonly Regex Pattern = new Regex(
            "^[A-Za-z0-9][A-Za-z0-9._+-]{1,127}$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static bool IsValid(string? id)
            => id != null && Pattern.IsMatch(id)
                && !id.Contains("..",
                    StringComparison.Ordinal);
    }

    /// <summary>Packages the hub must never uninstall: runtimes,
    /// VC++/WebView2, Defender, drivers, and Tempo itself.
    /// Removing them breaks other apps or the OS.</summary>
    public static class WingetDenylist
    {
        private static readonly string[] DeniedFragments =
        {
            "vcredist", "visualc++", "webview2", "defender",
            "windowsappruntime", "dotnet.runtime", "dotnet.desktopruntime",
            "microsoft.ui.xaml", "microsoft.vclibs", "driver",
            "tempo-pc-optimizer", "appinstaller", "winget"
        };

        public static bool IsDenied(string? id, string? name)
        {
            string haystack = ((id ?? "") + " " + (name ?? ""))
                .ToLowerInvariant();
            return DeniedFragments.Any(f => haystack.Contains(f));
        }
    }

    /// <summary>Closed curated catalog. Install is catalog-only
    /// by exact ID; there is no free search in this slice.
    /// Upgrade/uninstall operate on packages discovered from
    /// the winget source only.</summary>
    public static class WingetCatalog
    {
        public static readonly IReadOnlyList<CatalogApp> Apps = new[]
        {
            new CatalogApp("Google.Chrome", "Google Chrome",
                "Browser", true),
            new CatalogApp("Mozilla.Firefox", "Mozilla Firefox",
                "Browser", true),
            new CatalogApp("Microsoft.VisualStudioCode",
                "Visual Studio Code", "Dev", false),
            new CatalogApp("Git.Git", "Git", "Dev", true),
            new CatalogApp("7zip.7zip", "7-Zip", "Utility", true),
            new CatalogApp("VideoLAN.VLC", "VLC", "Media", true),
            new CatalogApp("Notepad++.Notepad++", "Notepad++",
                "Utility", true),
            new CatalogApp("Microsoft.PowerToys", "PowerToys",
                "Utility", true),
            new CatalogApp("Microsoft.WindowsTerminal",
                "Windows Terminal", "Utility", false),
            new CatalogApp("ShareX.ShareX", "ShareX",
                "Utility", false),
            new CatalogApp("OBSProject.OBSStudio", "OBS Studio",
                "Media", true),
            new CatalogApp("Discord.Discord", "Discord",
                "Chat", false)
        };
    }

    /// <summary>Argument construction. Agreements are accepted
    /// only with explicit user consent; without it every
    /// operation is blocked here, not just in the UI.</summary>
    public static class WingetArguments
    {
        public static IReadOnlyList<string> Build(
            WingetOperation op, bool consent, bool interactive)
        {
            if (!consent)
                throw new InvalidOperationException(
                    "Source/package agreements require explicit "
                    + "user consent first.");
            if (!WingetId.IsValid(op.Id))
                throw new InvalidOperationException(
                    "Invalid package ID: " + op.Id);
            if (op.Kind == WingetOperationKind.Uninstall
                && WingetDenylist.IsDenied(op.Id, op.Name))
                throw new InvalidOperationException(
                    "Package is on the uninstall denylist: "
                    + op.Id);
            var args = new List<string>
            {
                op.Kind switch
                {
                    WingetOperationKind.Install => "install",
                    WingetOperationKind.Upgrade => "upgrade",
                    _ => "uninstall"
                },
                "--id", op.Id,
                "--exact",
                "--source", "winget",
                "--accept-source-agreements",
                "--accept-package-agreements"
            };
            if (!interactive)
            {
                args.Add("--silent");
                args.Add("--disable-interactivity");
            }
            return args;
        }

        public static IReadOnlyList<string> Scan(bool upgrade)
            => new[]
            {
                upgrade ? "upgrade" : "list",
                "--source", "winget",
                "--accept-source-agreements"
            };
    }

    /// <summary>Offline-testable table parser. Spinner and
    /// progress lines are ignored; success is never inferred
    /// from output text.</summary>
    public static class WingetOutputParser
    {
        public static string? SanitizeLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return null;
            string trimmed = line.Trim();
            if (trimmed.All(c => "-\\|/ ".Contains(c)))
                return null;
            if (trimmed.All(c => "█▒░ ".Contains(c)
                    || char.IsDigit(c) || c == '%'))
                return null;
            return trimmed;
        }

        public static IReadOnlyList<DiscoveredPackage> ParseTable(
            IEnumerable<string> lines)
        {
            var packages = new List<DiscoveredPackage>();
            bool pastHeader = false;
            foreach (string raw in lines)
            {
                // Header separator is all dashes; check it on
                // the raw line before spinner sanitizing would
                // discard it as a spinner frame.
                string trimmedRaw = (raw ?? string.Empty).Trim();
                if (trimmedRaw.Length >= 3
                    && trimmedRaw.All(c => c == '-'))
                {
                    pastHeader = true;
                    continue;
                }
                string? line = SanitizeLine(raw);
                if (line == null) continue;
                if (!pastHeader) continue;
                var columns = Regex.Split(line, "\\s{2,}")
                    .Where(c => c.Length > 0).ToArray();
                // Name | Id | Version | [Available] | Source
                if (columns.Length < 4) continue;
                string id = columns[1];
                if (!WingetId.IsValid(id)) continue;
                string source = columns[columns.Length - 1];
                string available = columns.Length >= 5
                    ? columns[3] : string.Empty;
                packages.Add(new DiscoveredPackage(columns[0], id,
                    columns[2], available, source));
            }
            return packages;
        }
    }

    /// <summary>winget process seam. Direct exe invocation via
    /// ArgumentList only: no shell, no PowerShell, no runas.
    /// An installer that needs admin raises its own natural
    /// UAC prompt; Tempo never elevates winget.</summary>
    public interface IWingetRunner
    {
        bool IsAvailable { get; }
        Task<WingetRunResult> RunAsync(
            IReadOnlyList<string> args, TimeSpan timeout,
            Action<string>? onLine = null,
            CancellationToken ct = default);
    }

    public sealed class WindowsWingetRunner : IWingetRunner
    {
        public static string WingetPath => Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData),
            @"Microsoft\WindowsApps\winget.exe");

        public bool IsAvailable => File.Exists(WingetPath);

        // Raw lines are preserved for the parser: the table
        // header separator is all dashes, and sanitizing it
        // here would make every real table unparseable.
        // Sanitizing applies to the UI log only.
        internal static void CollectLine(string line,
            List<string> lines, object gate,
            Action<string>? onLine)
        {
            lock (gate) lines.Add(line);
            string? clean =
                WingetOutputParser.SanitizeLine(line);
            if (clean != null) onLine?.Invoke(clean);
        }

        public async Task<WingetRunResult> RunAsync(
            IReadOnlyList<string> args, TimeSpan timeout,
            Action<string>? onLine = null,
            CancellationToken ct = default)
        {
            if (!IsAvailable)
                throw new InvalidOperationException(
                    "winget.exe was not found. Install App "
                    + "Installer from the Microsoft Store.");
            var startInfo = new ProcessStartInfo
            {
                FileName = WingetPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (string arg in args)
                startInfo.ArgumentList.Add(arg);
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException(
                    "winget did not start.");
            var lines = new List<string>();
            var gate = new object();
            async Task DrainAsync(StreamReader reader)
            {
                string? line;
                while ((line = await reader.ReadLineAsync()
                           .ConfigureAwait(false)) != null)
                    CollectLine(line, lines, gate, onLine);
            }
            var drainOut = DrainAsync(process.StandardOutput);
            var drainErr = DrainAsync(process.StandardError);
            using var linked = CancellationTokenSource
                .CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeout);
            bool timedOut = false, cancelled = false;
            try
            {
                await process.WaitForExitAsync(linked.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = ct.IsCancellationRequested;
                timedOut = !cancelled;
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex)
                    when (ex is not OutOfMemoryException) { }
                try
                {
                    await process.WaitForExitAsync()
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                    when (ex is not OutOfMemoryException) { }
            }
            await Task.WhenAll(drainOut, drainErr)
                .ConfigureAwait(false);
            int exit = timedOut || cancelled ? -1 : process.ExitCode;
            return new WingetRunResult(exit, lines, timedOut,
                cancelled);
        }
    }

    /// <summary>Sequential queue executor. One operation at a
    /// time, never parallel, no upgrade-all: the user selects
    /// exact operations from a preview. Success requires the
    /// exit result plus a post-operation list probe; spinner
    /// output proves nothing. Every operation is ledgered as
    /// irreversible with before/after versions.</summary>
    public sealed class WinGetExecutor
    {
        public const string InstallActionId = "winget.install";
        public const string UpgradeActionId = "winget.upgrade";
        public const string UninstallActionId = "winget.uninstall";

        private readonly IWingetRunner _runner;
        private readonly IOptimizationTransactionEngine _engine;
        private readonly TimeSpan _installTimeout;
        private readonly TimeSpan _uninstallTimeout;

        public WinGetExecutor(IWingetRunner? runner = null,
            IOptimizationTransactionEngine? engine = null,
            TimeSpan? installTimeout = null,
            TimeSpan? uninstallTimeout = null)
        {
            _runner = runner ?? new WindowsWingetRunner();
            _engine = engine
                ?? new OptimizationTransactionEngine();
            _installTimeout = installTimeout
                ?? TimeSpan.FromMinutes(15);
            _uninstallTimeout = uninstallTimeout
                ?? TimeSpan.FromMinutes(5);
        }

        public async Task<WingetScan> ScanAsync(bool consent,
            CancellationToken ct = default)
        {
            if (!_runner.IsAvailable)
                return new WingetScan(false, string.Empty,
                    Array.Empty<DiscoveredPackage>(),
                    Array.Empty<DiscoveredPackage>());
            var version = await _runner.RunAsync(
                new[] { "--version" }, TimeSpan.FromSeconds(30),
                null, ct).ConfigureAwait(false);
            // Raw drain: skip spinner/progress frames.
            string versionText = version.Lines
                .Select(WingetOutputParser.SanitizeLine)
                .FirstOrDefault(l => l != null)
                ?? string.Empty;
            if (!consent)
                return new WingetScan(true, versionText,
                    Array.Empty<DiscoveredPackage>(),
                    Array.Empty<DiscoveredPackage>());
            var installed = await ProbeAsync(false, ct)
                .ConfigureAwait(false);
            var upgrades = await ProbeAsync(true, ct)
                .ConfigureAwait(false);
            return new WingetScan(true, versionText, installed,
                upgrades);
        }

        private async Task<IReadOnlyList<DiscoveredPackage>>
            ProbeAsync(bool upgrade, CancellationToken ct)
        {
            var result = await _runner.RunAsync(
                WingetArguments.Scan(upgrade),
                TimeSpan.FromMinutes(2), null, ct)
                .ConfigureAwait(false);
            return WingetOutputParser.ParseTable(result.Lines)
                .Where(p => string.Equals(p.Source, "winget",
                        StringComparison.OrdinalIgnoreCase)
                    && WingetId.IsValid(p.Id))
                .ToList();
        }

        public async Task<IReadOnlyList<WingetOpResult>>
            ExecuteQueueAsync(
                IReadOnlyList<WingetOperation> operations,
                bool consent, bool interactive,
                Action<string>? onLine = null,
                CancellationToken ct = default)
        {
            // Validate everything before any process starts:
            // consent, exact IDs, uninstall denylist.
            var planned = operations.Select(op => (Op: op,
                Args: WingetArguments.Build(op, consent,
                    interactive))).ToList();
            var results = new List<WingetOpResult>();
            if (planned.Count == 0) return results;
            await using var scope = await _engine.BeginAsync(
                new TransactionRequest("TxTitleWinGetHub", null,
                    "Slice9",
                    RestorePointMode: RestorePointMode.NotRequested),
                ct).ConfigureAwait(false);
            foreach (var (op, _) in planned)
            {
                await scope.RecordAsync(new StateChangeEntry(
                    ActionIdFor(op.Kind), op.Id,
                    new StateValue.Text(Describe(op, op.BeforeVersion)),
                    AfterState: null, IsReversible: false,
                    DateTimeOffset.UtcNow), ct)
                    .ConfigureAwait(false);
            }
            foreach (var (op, args) in planned)
            {
                if (ct.IsCancellationRequested)
                {
                    results.Add(new WingetOpResult(op, false,
                        "Cancelled before start.", -1));
                    await scope.MarkFailedAsync(
                        ActionIdFor(op.Kind), op.Id,
                        "Cancelled before start.",
                        CancellationToken.None)
                        .ConfigureAwait(false);
                    continue;
                }
                var result = await RunOneAsync(op, args, onLine, ct)
                    .ConfigureAwait(false);
                results.Add(result);
                if (result.Success)
                {
                    await scope.MarkAppliedAsync(
                        ActionIdFor(op.Kind), op.Id,
                        new StateValue.Text(result.Status), ct)
                        .ConfigureAwait(false);
                }
                else
                {
                    await scope.MarkFailedAsync(
                        ActionIdFor(op.Kind), op.Id,
                        result.Status, CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
            await scope.CommitAsync(CancellationToken.None)
                .ConfigureAwait(false);
            return results;
        }

        private async Task<WingetOpResult> RunOneAsync(
            WingetOperation op, IReadOnlyList<string> args,
            Action<string>? onLine, CancellationToken ct)
        {
            TimeSpan timeout = op.Kind
                == WingetOperationKind.Uninstall
                ? _uninstallTimeout : _installTimeout;
            WingetRunResult run;
            try
            {
                run = await _runner.RunAsync(args, timeout,
                    onLine, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
                when (ex is not OutOfMemoryException)
            {
                return new WingetOpResult(op, false,
                    "winget failed to run: " + ex.Message, -1);
            }
            if (run.TimedOut)
                return new WingetOpResult(op, false,
                    "Timed out; the winget process tree was "
                    + "stopped. The installer may have partially "
                    + "completed — verify in the list.", -1);
            if (run.Cancelled)
                return new WingetOpResult(op, false,
                    "Cancelled; the winget process tree was "
                    + "stopped.", -1);
            // Post-check: exit code alone never proves success.
            IReadOnlyList<DiscoveredPackage> after;
            try
            {
                after = await ProbeAsync(false,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
                when (ex is not OutOfMemoryException)
            {
                return new WingetOpResult(op, false,
                    "Post-check list failed: " + ex.Message,
                    run.ExitCode);
            }
            var found = after.FirstOrDefault(p =>
                string.Equals(p.Id, op.Id,
                    StringComparison.OrdinalIgnoreCase));
            bool success = op.Kind switch
            {
                WingetOperationKind.Install => found != null,
                WingetOperationKind.Uninstall => found == null,
                _ => found != null
                    && (op.AvailableVersion.Length == 0
                        || string.Equals(found.Version,
                            op.AvailableVersion,
                            StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(found.Version,
                            op.BeforeVersion,
                            StringComparison.OrdinalIgnoreCase))
            };
            string note = ExitNote(run.ExitCode);
            string status = success
                ? op.Kind + " verified: " + op.Id + " "
                    + (found?.Version ?? "absent")
                    + (note.Length > 0 ? " (" + note + ")" : "")
                : op.Kind + " not verified by post-check list "
                    + "for " + op.Id + " (exit " + run.ExitCode
                    + (note.Length > 0 ? ", " + note : "") + ").";
            return new WingetOpResult(op, success, status,
                run.ExitCode);
        }

        internal static string ExitNote(int exitCode) => exitCode switch
        {
            0 => string.Empty,
            3010 or 1641 => "restart required, not auto-restarted",
            1602 => "user cancelled the installer",
            1618 => "another installation is in progress",
            1603 => "installer fatal error; may need admin — "
                + "Tempo never elevates winget, the installer "
                + "prompts naturally or the operation is denied",
            _ => string.Empty
        };

        private static string ActionIdFor(WingetOperationKind kind)
            => kind switch
            {
                WingetOperationKind.Install => InstallActionId,
                WingetOperationKind.Upgrade => UpgradeActionId,
                _ => UninstallActionId
            };

        private static string Describe(WingetOperation op,
            string version)
            => op.Kind + " " + op.Id + " before="
                + (version.Length > 0 ? version : "absent")
                + " available=" + op.AvailableVersion;
    }
}
