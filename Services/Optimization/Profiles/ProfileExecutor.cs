using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Debloat;
using Tempo.Services.Optimization.Privacy;
using Tempo.Services.Optimization.Services;
using Tempo.Services.Optimization.Transactions;

namespace Tempo.Services.Optimization.Profiles
{
    public enum ProfileKind
    {
        Balanced,
        Gaming,
        Max
    }

    public enum ProfileApplyStatus
    {
        Applied,
        PartiallyApplied,
        Cancelled,
        Rejected,
        Failed,
        UnknownOutcome
    }

    public sealed record ProfileScan(
        IReadOnlyList<ServiceState> Services,
        IReadOnlyList<TweakState> Tweaks,
        IReadOnlyList<InstalledAppx> Debloat,
        string? DebloatError,
        DeviceFacts Device);

    public sealed record ProfilePreviewLine(
        string Key,
        string DiffText);

    /// <summary>Preview is a contract for the exact selection and
    /// exact before-state scanned; applying a stale preview is
    /// rejected, never silently re-based.</summary>
    public sealed record ProfilePreview(
        ProfileScan Scan,
        IReadOnlyList<string> SelectedKeys,
        IReadOnlyList<ProfilePreviewLine> Lines,
        bool HasSystem,
        bool HasUser,
        bool HasServices,
        bool HasDebloat,
        bool RequiresSignOut)
    {
        public bool IsEmpty => Lines.Count == 0;
    }

    public sealed record ProfileApplyResult(
        ProfileApplyStatus Status,
        IReadOnlyList<Guid> TransactionIds,
        string? Error = null,
        bool PortableWarning = false);

    /// <summary>
    /// Profiles are presets over live state, never blind apply:
    /// Balanced = core services to Manual + safe privacy tweaks;
    /// Gaming = Balanced + visual effects + SysMain only when the
    /// device proves SSD + RAM &gt;= 16 GB (Xbox and Spooler never
    /// enter Gaming); Max = Gaming + remaining privacy + eligible
    /// conditional services + debloat, warnings in the preview.
    /// Every item can be deselected. System items (services +
    /// system tweaks) apply as one transaction through one batch /
    /// one UAC; user items (user tweaks + debloat) as a second
    /// transaction. A refused UAC stops everything. Service
    /// changes are startup-type only, effective after restart;
    /// debloat is honestly irreversible.
    /// </summary>
    public sealed class ProfileExecutor
    {
        private readonly IOptimizationTransactionEngine _engine;
        private readonly BatchLauncher _batch;
        private readonly IServiceStore _services;
        private readonly ITweakRegistryStore _tweakStore;
        private readonly TweakExecutor _tweaks;
        private readonly DebloatExecutor _debloat;
        private readonly IDeviceProbe _device;
        private readonly Action _notifyVisualEffects;

        public ProfileExecutor(
            IOptimizationTransactionEngine? engine = null,
            BatchLauncher? batch = null,
            IServiceStore? services = null,
            ITweakRegistryStore? tweakStore = null,
            DebloatExecutor? debloat = null,
            IDeviceProbe? device = null,
            Action? notifyVisualEffects = null)
        {
            _batch = batch ?? new BatchLauncher();
            _services = services ?? new WindowsServiceStore();
            _tweakStore = tweakStore ?? new WindowsTweakRegistryStore();
            _debloat = debloat ?? new DebloatExecutor();
            _device = device ?? new WindowsDeviceProbe();
            _notifyVisualEffects = notifyVisualEffects
                ?? WindowsVisualEffectsNotifier.Notify;
            _engine = engine ?? new OptimizationTransactionEngine(
                PrivacyStateRestorers.CreateAll(_tweakStore, _batch,
                        _notifyVisualEffects)
                    .Concat(ServiceStateRestorers.CreateAll(_services,
                        _batch))
                    .ToList());
            _tweaks = new TweakExecutor(_engine, _batch, _tweakStore,
                _notifyVisualEffects);
        }

        public static string ServiceKey(string name) => "service:" + name;
        public static string PrivacyKey(string id) => "privacy:" + id;
        public static string DebloatKey(string name) => "debloat:" + name;

        public async Task<ProfileScan> ScanAsync(
            CancellationToken ct = default)
        {
            DeviceFacts device;
            try
            {
                device = _device.Read();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                device = new DeviceFacts(null, 0);
            }
            var services = new List<ServiceState>();
            foreach (var service in ServiceCatalog.All)
            {
                ServiceSnapshot snapshot;
                try
                {
                    snapshot = _services.Read(service.Name);
                }
                catch (Exception ex)
                    when (ex is not OutOfMemoryException)
                {
                    snapshot = new ServiceSnapshot(service.Name, true,
                        null, false, Array.Empty<string>());
                }
                services.Add(ServiceCatalog.Classify(service, snapshot,
                    device));
            }
            var tweaks = await _tweaks.ReadStatesAsync(ct)
                .ConfigureAwait(false);
            IReadOnlyList<InstalledAppx> debloat =
                Array.Empty<InstalledAppx>();
            string? debloatError = null;
            try
            {
                debloat = await _debloat.ScanAsync(ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException
                and not OperationCanceledException)
            {
                debloatError = ex.Message;
            }
            return new ProfileScan(services, tweaks, debloat,
                debloatError, device);
        }

        public IReadOnlyList<string> DefaultSelection(
            ProfileKind profile, ProfileScan scan)
        {
            var keys = new List<string>();
            foreach (var state in scan.Services)
            {
                if (!state.CanApply)
                    continue;
                bool include = profile switch
                {
                    ProfileKind.Balanced =>
                        state.Service.Tier == ServiceTier.Core,
                    ProfileKind.Gaming =>
                        state.Service.Tier == ServiceTier.Core
                        || state.Service.Name == ServiceCatalog.SysMainName,
                    _ => true
                };
                if (include)
                    keys.Add(ServiceKey(state.Service.Name));
            }
            foreach (var state in scan.Tweaks)
            {
                if (!state.CanApply)
                    continue;
                bool include = profile switch
                {
                    ProfileKind.Balanced =>
                        state.Tweak.Risk == TweakRisk.Safe,
                    ProfileKind.Gaming =>
                        state.Tweak.Risk == TweakRisk.Safe
                        || state.Tweak.Id
                            == TweakCatalog.VisualEffectsId,
                    _ => true
                };
                if (include)
                    keys.Add(PrivacyKey(state.Tweak.Id));
            }
            if (profile == ProfileKind.Max)
            {
                foreach (var package in scan.Debloat)
                    keys.Add(DebloatKey(package.Name));
            }
            return keys;
        }

        public ProfilePreview Preview(ProfileScan scan,
            IReadOnlyList<string> selectedKeys)
        {
            var selected = selectedKeys.Distinct(StringComparer.Ordinal)
                .ToList();
            var lines = new List<ProfilePreviewLine>();
            var serviceLines = SelectedServices(scan, selected);
            var tweakLines = SelectedTweaks(scan, selected);
            var debloatLines = SelectedDebloat(scan, selected);
            foreach (var state in serviceLines)
            {
                string diff = state.Service.Name + ": "
                    + ServiceStartupWire.ToWire(
                        state.Snapshot.StartupType!.Value)
                    + " -> manual";
                if (state.Snapshot.IsRunning)
                    diff += " (running now; not stopped, effective "
                        + "after restart)";
                if (state.Snapshot.RunningDependents.Count > 0)
                {
                    diff += " [running dependents: "
                        + string.Join(", ",
                            state.Snapshot.RunningDependents) + "]";
                }
                lines.Add(new ProfilePreviewLine(
                    ServiceKey(state.Service.Name), diff));
            }
            var tweakPreview = _tweaks.Preview(scan.Tweaks,
                tweakLines.Select(s => s.Tweak.Id).ToList());
            foreach (var line in tweakPreview.Lines)
            {
                lines.Add(new ProfilePreviewLine(
                    PrivacyKey(line.Tweak.Id),
                    line.Tweak.Id + ": "
                    + string.Join("; ", line.DiffLines)));
            }
            foreach (var package in debloatLines)
            {
                lines.Add(new ProfilePreviewLine(
                    DebloatKey(package.Name),
                    "Remove " + package.PackageFullName
                    + " (current user only, irreversible; reinstall "
                    + "from Microsoft Store)"));
            }
            bool hasSystem = serviceLines.Count > 0
                || tweakLines.Any(s =>
                    s.Tweak.Scope == TweakScope.System);
            bool hasUser = debloatLines.Count > 0
                || tweakLines.Any(s =>
                    s.Tweak.Scope == TweakScope.User);
            return new ProfilePreview(scan, selected, lines, hasSystem,
                hasUser, serviceLines.Count > 0,
                debloatLines.Count > 0,
                tweakLines.Any(s => s.Tweak.RequiresSignOut));
        }

        public async Task<ProfileApplyResult> ApplyAsync(
            ProfilePreview preview, CancellationToken ct = default)
        {
            if (preview.IsEmpty)
            {
                return new ProfileApplyResult(
                    ProfileApplyStatus.Applied, Array.Empty<Guid>());
            }
            // Re-scan: stale state rejects instead of overwriting.
            var current = await ScanAsync(ct).ConfigureAwait(false);
            string? stale = FindStale(preview, current);
            if (stale != null)
            {
                return new ProfileApplyResult(
                    ProfileApplyStatus.Rejected, Array.Empty<Guid>(),
                    stale);
            }
            var transactionIds = new List<Guid>();
            bool portableWarning = false;
            var services = SelectedServices(current,
                preview.SelectedKeys);
            var tweaks = SelectedTweaks(current, preview.SelectedKeys);
            var systemTweaks = tweaks.Where(s =>
                s.Tweak.Scope == TweakScope.System).ToList();
            var userTweaks = tweaks.Where(s =>
                s.Tweak.Scope == TweakScope.User).ToList();
            var debloat = SelectedDebloat(current,
                preview.SelectedKeys);

            if (services.Count > 0 || systemTweaks.Count > 0)
            {
                var system = await ApplySystemAsync(services,
                    systemTweaks, ct).ConfigureAwait(false);
                transactionIds.AddRange(system.TransactionIds);
                portableWarning = system.PortableWarning;
                if (system.Status != ProfileApplyStatus.Applied)
                {
                    return system with
                    {
                        TransactionIds = transactionIds
                    };
                }
            }
            if (userTweaks.Count > 0 || debloat.Count > 0)
            {
                var user = await ApplyUserAsync(userTweaks, debloat,
                    ct).ConfigureAwait(false);
                transactionIds.AddRange(user.TransactionIds);
                return user with
                {
                    TransactionIds = transactionIds,
                    PortableWarning = portableWarning
                };
            }
            return new ProfileApplyResult(ProfileApplyStatus.Applied,
                transactionIds, null, portableWarning);
        }

        private string? FindStale(ProfilePreview preview,
            ProfileScan current)
        {
            foreach (var before in SelectedServices(preview.Scan,
                         preview.SelectedKeys))
            {
                var now = current.Services.First(s =>
                    s.Service.Name == before.Service.Name);
                if (!now.CanApply
                    || now.Snapshot.StartupType
                        != before.Snapshot.StartupType)
                {
                    return "Service state changed since preview: "
                        + before.Service.Name + ". Scan again.";
                }
            }
            foreach (var before in SelectedTweaks(preview.Scan,
                         preview.SelectedKeys))
            {
                var now = current.Tweaks.First(s =>
                    s.Tweak.Id == before.Tweak.Id);
                if (!now.CanApply || !SnapshotsEqual(before, now))
                {
                    return "Tweak state changed since preview: "
                        + before.Tweak.Id + ". Scan again.";
                }
            }
            foreach (var before in SelectedDebloat(preview.Scan,
                         preview.SelectedKeys))
            {
                var now = current.Debloat.FirstOrDefault(p =>
                    p.Name == before.Name);
                if (now == null
                    || now.PackageFullName != before.PackageFullName)
                {
                    return "Package state changed since preview: "
                        + before.Name + ". Scan again.";
                }
            }
            return null;
        }

        private static bool SnapshotsEqual(TweakState left,
            TweakState right)
            => left.Tweak.Values.All(spec => string.Equals(
                left.Snapshot.Values.TryGetValue(spec.Name, out var a)
                    ? a : null,
                right.Snapshot.Values.TryGetValue(spec.Name, out var b)
                    ? b : null,
                StringComparison.Ordinal));

        internal (List<StateChangeEntry> Entries, List<BatchStep> Steps)
            BuildSystemSteps(IReadOnlyList<ServiceState> services,
                IReadOnlyList<TweakState> systemTweaks, int startIndex)
        {
            var entries = new List<StateChangeEntry>();
            var steps = new List<BatchStep>();
            int index = startIndex;
            foreach (var state in services)
            {
                var before = new StateValue.Text(
                    ServiceStartupWire.ToWire(
                        state.Snapshot.StartupType!.Value));
                entries.Add(new StateChangeEntry(
                    BatchActionAllowlist.ServiceStartupTypeActionId,
                    state.Service.Name, before, AfterState: null,
                    IsReversible: true, DateTimeOffset.UtcNow));
                steps.Add(new BatchStep("s" + (++index),
                    BatchActionAllowlist.ServiceStartupTypeActionId,
                    state.Service.Name, before,
                    ServiceBatchParameters.For(state.Service.Name,
                        "apply", "manual")));
            }
            foreach (var state in systemTweaks)
            {
                entries.Add(new StateChangeEntry(
                    BatchActionAllowlist.PrivacySystemTweakActionId,
                    state.Tweak.Id, state.Snapshot.ToStateValue(),
                    AfterState: null, IsReversible: true,
                    DateTimeOffset.UtcNow));
                steps.Add(new BatchStep("s" + (++index),
                    BatchActionAllowlist.PrivacySystemTweakActionId,
                    state.Tweak.Id, state.Snapshot.ToStateValue(),
                    PrivacyBatchParameters.For(state.Tweak, "apply",
                        TweakSnapshotCodec.AppliedValues(state.Tweak))));
            }
            return (entries, steps);
        }

        internal string? FindStaleFor(ProfilePreview preview,
            ProfileScan current) => FindStale(preview, current);

        internal static List<ServiceState> ServicesFor(
            ProfileScan scan, IReadOnlyList<string> keys)
            => SelectedServices(scan, keys);

        internal static List<TweakState> TweaksFor(
            ProfileScan scan, IReadOnlyList<string> keys)
            => SelectedTweaks(scan, keys);

        internal static List<InstalledAppx> DebloatFor(
            ProfileScan scan, IReadOnlyList<string> keys)
            => SelectedDebloat(scan, keys);

        private async Task<ProfileApplyResult> ApplySystemAsync(
            List<ServiceState> services, List<TweakState> systemTweaks,
            CancellationToken ct)
        {
            await using var scope = await _engine.BeginAsync(
                new TransactionRequest("TxTitleServicesProfile", null,
                    "Slice6",
                    RestorePointMode:
                        RestorePointMode.DeferredToElevatedHelper),
                ct).ConfigureAwait(false);
            var (entries, steps) = BuildSystemSteps(services,
                systemTweaks, 0);
            foreach (var entry in entries)
                await scope.RecordAsync(entry, ct)
                    .ConfigureAwait(false);
            var outcome = await _batch.ExecuteAsync(scope, steps,
                requestRestorePoint: true, "TxRestorePointBatch", ct)
                .ConfigureAwait(false);
            return outcome.Status switch
            {
                BatchLaunchStatus.Completed => new ProfileApplyResult(
                    outcome.Result != null && outcome.Result.Steps.Any(
                        s => s.Status != BatchStepStatus.Applied)
                        ? ProfileApplyStatus.PartiallyApplied
                        : ProfileApplyStatus.Applied,
                    new[] { scope.TransactionId }, null,
                    outcome.PortableWarning),
                BatchLaunchStatus.Cancelled => new ProfileApplyResult(
                    ProfileApplyStatus.Cancelled,
                    new[] { scope.TransactionId }, null,
                    outcome.PortableWarning),
                BatchLaunchStatus.Rejected => new ProfileApplyResult(
                    ProfileApplyStatus.Rejected,
                    new[] { scope.TransactionId }, outcome.Error,
                    outcome.PortableWarning),
                BatchLaunchStatus.FailedToLaunch
                    => new ProfileApplyResult(
                        ProfileApplyStatus.Failed,
                        new[] { scope.TransactionId }, outcome.Error,
                        outcome.PortableWarning),
                _ => new ProfileApplyResult(
                    ProfileApplyStatus.UnknownOutcome,
                    new[] { scope.TransactionId }, outcome.Error,
                    outcome.PortableWarning)
            };
        }

        private async Task<ProfileApplyResult> ApplyUserAsync(
            List<TweakState> userTweaks, List<InstalledAppx> debloat,
            CancellationToken ct)
        {
            await using var scope = await _engine.BeginAsync(
                new TransactionRequest("TxTitleServicesProfile", null,
                    "Slice6",
                    RestorePointMode: RestorePointMode.NotRequested),
                ct).ConfigureAwait(false);
            bool failed = await ApplyUserIntoScopeAsync(scope,
                userTweaks, debloat, ct).ConfigureAwait(false);
            var status = await scope.CommitAsync(ct)
                .ConfigureAwait(false);
            return new ProfileApplyResult(
                !failed && status == TransactionStatus.Committed
                    ? ProfileApplyStatus.Applied
                    : ProfileApplyStatus.PartiallyApplied,
                new[] { scope.TransactionId });
        }

        internal async Task<bool> ApplyUserIntoScopeAsync(
            ITransactionScope scope,
            IReadOnlyList<TweakState> userTweaks,
            IReadOnlyList<InstalledAppx> debloat,
            CancellationToken ct)
        {
            foreach (var state in userTweaks)
            {
                await scope.RecordAsync(new StateChangeEntry(
                    TweakExecutor.UserActionId, state.Tweak.Id,
                    state.Snapshot.ToStateValue(), AfterState: null,
                    IsReversible: true, DateTimeOffset.UtcNow), ct)
                    .ConfigureAwait(false);
            }
            foreach (var package in debloat)
            {
                string identity = JsonSerializer.Serialize(new
                {
                    package.Name,
                    package.PackageFullName,
                    package.Version,
                    Reinstall = "Microsoft Store: " + package.Name
                });
                await scope.RecordAsync(new StateChangeEntry(
                    DebloatExecutor.ActionId, package.Name,
                    new StateValue.Text(identity), AfterState: null,
                    IsReversible: false, DateTimeOffset.UtcNow), ct)
                    .ConfigureAwait(false);
            }
            bool anyFailed = false;
            foreach (var state in userTweaks)
            {
                if (anyFailed) break;
                try
                {
                    foreach (var spec in state.Tweak.Values)
                    {
                        _tweakStore.Write(spec.Hive, spec.SubKey,
                            spec.Name, spec.AppliedEncoded);
                    }
                    var after = new TweakSnapshot(state.Tweak,
                        TweakSnapshotCodec.AppliedValues(state.Tweak));
                    await scope.MarkAppliedAsync(
                        TweakExecutor.UserActionId, state.Tweak.Id,
                        after.ToStateValue(), ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                    when (ex is not OutOfMemoryException)
                {
                    anyFailed = true;
                    await scope.MarkFailedAsync(
                        TweakExecutor.UserActionId, state.Tweak.Id,
                        ex.Message, ct).ConfigureAwait(false);
                }
            }
            foreach (var package in debloat)
            {
                if (anyFailed) break;
                try
                {
                    await _debloat.RemoveVerifiedAsync(package.Name,
                        ct).ConfigureAwait(false);
                    await scope.MarkAppliedAsync(
                        DebloatExecutor.ActionId, package.Name,
                        new StateValue.Missing(), ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                    when (ex is not OutOfMemoryException
                        and not OperationCanceledException)
                {
                    anyFailed = true;
                    await scope.MarkFailedAsync(
                        DebloatExecutor.ActionId, package.Name,
                        ex.Message, ct).ConfigureAwait(false);
                }
            }
            if (userTweaks.Any(s =>
                    s.Tweak.Id == TweakCatalog.VisualEffectsId))
                _notifyVisualEffects();
            return anyFailed;
        }

        private static List<ServiceState> SelectedServices(
            ProfileScan scan, IReadOnlyList<string> selectedKeys)
        {
            var selected = new HashSet<string>(selectedKeys,
                StringComparer.Ordinal);
            return scan.Services
                .Where(s => s.CanApply
                    && selected.Contains(ServiceKey(s.Service.Name)))
                .ToList();
        }

        private static List<TweakState> SelectedTweaks(
            ProfileScan scan, IReadOnlyList<string> selectedKeys)
        {
            var selected = new HashSet<string>(selectedKeys,
                StringComparer.Ordinal);
            return scan.Tweaks
                .Where(s => s.CanApply
                    && selected.Contains(PrivacyKey(s.Tweak.Id)))
                .ToList();
        }

        private static List<InstalledAppx> SelectedDebloat(
            ProfileScan scan, IReadOnlyList<string> selectedKeys)
        {
            var selected = new HashSet<string>(selectedKeys,
                StringComparer.Ordinal);
            return scan.Debloat
                .Where(p => selected.Contains(DebloatKey(p.Name)))
                .ToList();
        }
    }
}
