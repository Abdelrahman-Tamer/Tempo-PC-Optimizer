using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Boot;
using Tempo.Services.Optimization.Cleaner;
using Tempo.Services.Optimization.Privacy;
using Tempo.Services.Optimization.Profiles;
using Tempo.Services.Optimization.Services;
using Tempo.Services.Optimization.Transactions;

namespace Tempo.Services.Optimization.SmartCare
{
    public enum SmartCareStatus
    {
        Applied, PartiallyApplied, Cancelled, Rejected, Failed,
        UnknownOutcome
    }

    /// <summary>Read-only boot summary: Smart Care never disables a
    /// startup item; the user reviews each one in Boot Inspector.</summary>
    public sealed record BootSummary(
        int ReviewableCount, int ProtectedCount, string? Error);

    public sealed record SmartCareScan(
        CleanerCatalog Catalog,
        ProfileScan Profile,
        BootSummary Boot);

    public sealed record SmartCarePreview(
        CleanerPreview Cleaner,
        ProfilePreview Profile,
        BootSummary Boot,
        IReadOnlyList<string> Lines)
    {
        public bool IsEmpty => Profile.IsEmpty
            && !Cleaner.Categories.Any(c => c.CanExecute
                && c.FileCount > 0);
        public bool HasSystem => Profile.HasSystem
            || Cleaner.Categories.Any(c => c.CanExecute
                && c.Category.Scope == CleanerScope.System);
    }

    public sealed record SmartCareResult(
        SmartCareStatus Status,
        IReadOnlyList<Guid> TransactionIds,
        IReadOnlyList<CleanerCategoryResult> CleanerResults,
        string? Error = null,
        bool PortableWarning = false);

    /// <summary>
    /// One-Click Smart Care coordinator: safe Cleaner defaults +
    /// Balanced profile only by default, exact preview, system work
    /// from both modules in ONE batch / one UAC / one transaction,
    /// then user work in a second transaction. A refused UAC stops
    /// everything before any user change. No health score, no new
    /// BatchActionId (registry stays at the approved eight), DISM
    /// and debloat stay in their own screens.
    /// </summary>
    public sealed class SmartCareExecutor
    {
        private readonly IOptimizationTransactionEngine _engine;
        private readonly BatchLauncher _batch;
        private readonly CleanerCatalog _catalog;
        private readonly CleanerScanner _scanner;
        private readonly CleanerExecutor _cleaner;
        private readonly ProfileExecutor _profiles;
        private readonly Func<CancellationToken, Task<BootSummary>>
            _bootSummary;

        public SmartCareExecutor(
            IOptimizationTransactionEngine? engine = null,
            BatchLauncher? batch = null,
            CleanerCatalog? catalog = null,
            CleanerScanner? scanner = null,
            CleanerExecutor? cleaner = null,
            ProfileExecutor? profiles = null,
            Func<CancellationToken, Task<BootSummary>>? bootSummary = null,
            IServiceStore? services = null,
            ITweakRegistryStore? tweakStore = null,
            IDeviceProbe? device = null,
            IBrowserProcessProbe? browserProbe = null,
            Tempo.Services.Optimization.Debloat.DebloatExecutor?
                debloat = null,
            IDevToolProcessProbe? devProbe = null)
        {
            _batch = batch ?? new BatchLauncher();
            _catalog = catalog ?? new CleanerCatalog();
            var privacyTraces = new PrivacyTraces();
            var store = tweakStore ?? new WindowsTweakRegistryStore();
            var serviceStore = services ?? new WindowsServiceStore();
            _engine = engine ?? new OptimizationTransactionEngine(
                PrivacyStateRestorers.CreateAll(store, _batch)
                    .Concat(ServiceStateRestorers.CreateAll(
                        serviceStore, _batch))
                    .Concat(new[] { privacyTraces.CreateRestorer() })
                    .ToList());
            _scanner = scanner ?? new CleanerScanner(_catalog,
                browserProbe: browserProbe, devProbe: devProbe);
            _cleaner = cleaner ?? new CleanerExecutor(_engine, _batch,
                browserProbe: browserProbe, privacy: privacyTraces,
                devProbe: devProbe);
            _profiles = profiles ?? new ProfileExecutor(_engine,
                _batch, serviceStore, store, debloat, device);
            _bootSummary = bootSummary ?? DefaultBootSummaryAsync;
        }

        public CleanerCatalog Catalog => _catalog;

        private static async Task<BootSummary> DefaultBootSummaryAsync(
            CancellationToken ct)
        {
            try
            {
                var scan = await new BootInspector().ScanAsync(ct)
                    .ConfigureAwait(false);
                int reviewable = scan.Entries.Count(e =>
                    e.Classification != BootClassification.Protected
                    && e.IsEnabled);
                int protectedCount = scan.Entries.Count(e =>
                    e.Classification == BootClassification.Protected);
                return new BootSummary(reviewable, protectedCount, null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException
                and not OperationCanceledException)
            {
                return new BootSummary(0, 0, ex.Message);
            }
        }

        public async Task<SmartCareScan> ScanAsync(
            CancellationToken ct = default)
        {
            var profile = await _profiles.ScanAsync(ct)
                .ConfigureAwait(false);
            var boot = await _bootSummary(ct).ConfigureAwait(false);
            return new SmartCareScan(_catalog, profile, boot);
        }

        /// <summary>Default selection keys: safe cleaner categories
        /// plus Balanced profile items. Nothing irreversible-sensitive,
        /// conditional, debloat, DISM, dev or sleep is default.</summary>
        public IReadOnlyList<string> DefaultCleanerKeys()
            => _catalog.Categories
                .Where(c => c.DefaultSelected && !c.IsOptIn)
                .Select(c => CleanerKey(c.Id)).ToList();

        public IReadOnlyList<string> DefaultProfileKeys(
            ProfileScan scan)
            => _profiles.DefaultSelection(ProfileKind.Balanced, scan);

        public static string CleanerKey(CleanerCategoryId id)
            => "cleaner:" + id;

        public static bool TryParseCleanerKey(string key,
            out CleanerCategoryId id)
        {
            id = default;
            if (!key.StartsWith("cleaner:", StringComparison.Ordinal))
                return false;
            return Enum.TryParse(key.Substring(8), out id)
                && Enum.IsDefined(typeof(CleanerCategoryId), id);
        }

        public async Task<SmartCarePreview> PreviewAsync(
            SmartCareScan scan, IReadOnlyList<string> selectedKeys,
            CancellationToken ct = default)
        {
            var cleanerIds = selectedKeys
                .Where(k => TryParseCleanerKey(k, out _))
                .Select(k => { TryParseCleanerKey(k, out var id); return id; })
                .Where(id => id != CleanerCategoryId.DismComponentCleanup)
                .Distinct().ToList();
            var cleaner = await _scanner.ScanAsync(cleanerIds, null, ct)
                .ConfigureAwait(false);
            var profileKeys = selectedKeys
                .Where(k => !k.StartsWith("cleaner:",
                    StringComparison.Ordinal)).ToList();
            var profile = _profiles.Preview(scan.Profile, profileKeys);
            var lines = new List<string>();
            foreach (var item in cleaner.Categories)
            {
                if (!item.CanExecute)
                {
                    lines.Add(item.Category.Id + ": skipped ("
                        + item.SkipReason + ")");
                    continue;
                }
                if (item.FileCount == 0) continue;
                lines.Add(item.Category.Id + ": " + item.FileCount
                    + " files, " + item.LogicalBytes
                    + " logical bytes"
                    + (item.Category.IsReversible
                        ? " (reversible)"
                        : " (irreversible deletion)"));
            }
            lines.AddRange(profile.Lines.Select(l => l.DiffText));
            return new SmartCarePreview(cleaner, profile, scan.Boot,
                lines);
        }

        public async Task<SmartCareResult> ApplyAsync(
            SmartCareScan scan, SmartCarePreview preview,
            CancellationToken ct = default)
        {
            var cleanerSelected = preview.Cleaner.Categories
                .Where(c => c.CanExecute).ToList();
            foreach (var item in cleanerSelected)
            {
                if (_cleaner.IsDevToolRunning(item.Category.Id))
                    return Reject("Dev tool is running: "
                        + item.Category.Id + ". Scan again.");
                if (item.Category.BrowserKey != null
                    && _cleaner.IsBrowserRunning(
                        item.Category.BrowserKey))
                    return Reject("Browser is running: "
                        + item.Category.BrowserKey + ". Scan again.");
            }
            // Profile stale check against live state.
            var current = await _profiles.ScanAsync(ct)
                .ConfigureAwait(false);
            string? stale = _profiles.FindStaleFor(preview.Profile,
                current);
            if (stale != null) return Reject(stale);

            var services = ProfileExecutor.ServicesFor(current,
                preview.Profile.SelectedKeys);
            var tweaks = ProfileExecutor.TweaksFor(current,
                preview.Profile.SelectedKeys);
            var systemTweaks = tweaks.Where(t =>
                t.Tweak.Scope == TweakScope.System).ToList();
            var userTweaks = tweaks.Where(t =>
                t.Tweak.Scope == TweakScope.User).ToList();
            var systemCleaner = cleanerSelected.Where(c =>
                c.Category.Scope == CleanerScope.System).ToList();
            var userCleaner = cleanerSelected.Where(c =>
                c.Category.Scope == CleanerScope.User).ToList();

            var transactionIds = new List<Guid>();
            var cleanerResults = new List<CleanerCategoryResult>();
            bool portableWarning = false;
            bool partial = false;

            if (services.Count > 0 || systemTweaks.Count > 0
                || systemCleaner.Count > 0)
            {
                bool reversibleSystem = services.Count > 0
                    || systemTweaks.Count > 0;
                await using var scope = await _engine.BeginAsync(
                    new TransactionRequest("TxTitleSmartCare", null,
                        "Slice7",
                        RestorePointMode: reversibleSystem
                            ? RestorePointMode.DeferredToElevatedHelper
                            : RestorePointMode.NotRequested),
                    ct).ConfigureAwait(false);
                var (profileEntries, steps) = _profiles
                    .BuildSystemSteps(services, systemTweaks, 0);
                var (cleanerEntries, cleanerSteps) = _cleaner
                    .BuildSystemSteps(preview.Cleaner, systemCleaner,
                        steps.Count);
                steps.AddRange(cleanerSteps);
                foreach (var entry in profileEntries
                             .Concat(cleanerEntries))
                    await scope.RecordAsync(entry, ct)
                        .ConfigureAwait(false);
                var outcome = await _batch.ExecuteAsync(scope, steps,
                    requestRestorePoint: reversibleSystem,
                    "TxRestorePointBatch", ct).ConfigureAwait(false);
                transactionIds.Add(scope.TransactionId);
                portableWarning = outcome.PortableWarning;
                CleanerExecutor.CollectSystemResults(outcome,
                    systemCleaner, cleanerResults);
                if (outcome.Status != BatchLaunchStatus.Completed)
                {
                    // Refused/failed UAC stops everything: no user
                    // change has happened yet.
                    return new SmartCareResult(
                        MapStatus(outcome.Status), transactionIds,
                        cleanerResults, outcome.Error,
                        portableWarning);
                }
                partial = outcome.Result != null
                    && outcome.Result.Steps.Any(s =>
                        s.Status != BatchStepStatus.Applied);
            }

            if (userTweaks.Count > 0 || userCleaner.Count > 0)
            {
                await using var scope = await _engine.BeginAsync(
                    new TransactionRequest("TxTitleSmartCare", null,
                        "Slice7",
                        RestorePointMode:
                            RestorePointMode.NotRequested),
                    ct).ConfigureAwait(false);
                bool failed = await _profiles.ApplyUserIntoScopeAsync(
                    scope, userTweaks,
                    Array.Empty<Tempo.Services.Optimization.Debloat
                        .InstalledAppx>(), ct).ConfigureAwait(false);
                if (!failed)
                {
                    failed = await _cleaner.ExecuteUserIntoScopeAsync(
                        scope, preview.Cleaner, userCleaner,
                        cleanerResults, ct).ConfigureAwait(false);
                }
                var status = await scope.CommitAsync(ct)
                    .ConfigureAwait(false);
                transactionIds.Add(scope.TransactionId);
                partial = partial || failed
                    || status != TransactionStatus.Committed;
            }

            return new SmartCareResult(
                partial ? SmartCareStatus.PartiallyApplied
                    : SmartCareStatus.Applied,
                transactionIds, cleanerResults, null, portableWarning);
        }

        private static SmartCareResult Reject(string error)
            => new SmartCareResult(SmartCareStatus.Rejected,
                Array.Empty<Guid>(),
                Array.Empty<CleanerCategoryResult>(), error);

        private static SmartCareStatus MapStatus(
            BatchLaunchStatus status) => status switch
            {
                BatchLaunchStatus.Cancelled =>
                    SmartCareStatus.Cancelled,
                BatchLaunchStatus.Rejected => SmartCareStatus.Rejected,
                BatchLaunchStatus.FailedToLaunch =>
                    SmartCareStatus.Failed,
                _ => SmartCareStatus.UnknownOutcome
            };
    }
}
