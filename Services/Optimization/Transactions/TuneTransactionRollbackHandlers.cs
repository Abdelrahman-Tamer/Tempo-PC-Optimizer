using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services.Elevation;

namespace Tempo.Services.Optimization.Transactions
{
    public interface IHkcuPrivacyStore
    {
        void RestoreSnapshot(string tweakId, StateValue beforeState);
    }

    public interface IPowerPlanStore
    {
        bool SetActiveScheme(Guid guid);
    }

    public interface IVisualFxStore
    {
        bool RestoreSnapshot(StateValue beforeState);
    }

    /// <summary>
    /// Rollback handlers for Tune (HKCU & HKLM Privacy Tweaks, Safe Services
    /// startup types, Power Plans, and HKCU Visual Effects).
    /// </summary>
    public sealed class TuneTransactionRollbackHandler : ITransactionRollbackHandler
    {
        private readonly Func<bool> _isPortableProvider;
        private readonly IHkcuPrivacyStore _hkcuStore;
        private readonly IPowerPlanStore _powerPlanStore;
        private readonly IVisualFxStore _visualFxStore;
        private readonly Func<IReadOnlyList<BatchStep>, CancellationToken, Task<RollbackStepResult>> _elevatedExecutor;

        private TuneTransactionRollbackHandler(
            string actionId,
            Func<bool> isPortableProvider,
            IHkcuPrivacyStore hkcuStore,
            IPowerPlanStore powerPlanStore,
            IVisualFxStore visualFxStore,
            Func<IReadOnlyList<BatchStep>, CancellationToken, Task<RollbackStepResult>> elevatedExecutor)
        {
            ActionId = actionId;
            _isPortableProvider = isPortableProvider;
            _hkcuStore = hkcuStore;
            _powerPlanStore = powerPlanStore;
            _visualFxStore = visualFxStore;
            _elevatedExecutor = elevatedExecutor;
        }

        public string ActionId { get; }

        public static IReadOnlyList<ITransactionRollbackHandler> CreateAll(
            Func<bool> isPortableProvider,
            BatchElevationClient elevationClient)
        {
            if (isPortableProvider == null) throw new ArgumentNullException(nameof(isPortableProvider));
            if (elevationClient == null) throw new ArgumentNullException(nameof(elevationClient));

            return CreateAll(
                isPortableProvider,
                new WindowsHkcuPrivacyStore(),
                new WindowsPowerPlanStore(),
                new WindowsVisualFxStore(),
                async (steps, ct) =>
                {
                    var outcome = await elevationClient.ExecuteAsync(
                        Guid.NewGuid(),
                        steps,
                        requestRestorePoint: false,
                        restorePointDescriptionKey: "TxRollbackTune",
                        ct).ConfigureAwait(false);

                    return outcome.Status == BatchLaunchStatus.Completed && outcome.ExitCode == BatchElevatedRunner.ExitOk
                        ? new RollbackStepResult(true)
                        : new RollbackStepResult(false, outcome.Error ?? "Elevated Tune rollback did not complete.");
                });
        }

        public static IReadOnlyList<ITransactionRollbackHandler> CreateAll(
            Func<bool> isPortableProvider,
            IHkcuPrivacyStore hkcuStore,
            IPowerPlanStore powerPlanStore,
            IVisualFxStore visualFxStore,
            Func<IReadOnlyList<BatchStep>, CancellationToken, Task<RollbackStepResult>> elevatedExecutor)
        {
            string[] actions =
            {
                TuneConstants.PrivacyHkcuActionId,
                BatchActionAllowlist.PrivacySystemTweakActionId,
                BatchActionAllowlist.ServiceStartupTypeActionId,
                TuneConstants.PowerPlanActionId,
                TuneConstants.VisualFxActionId
            };

            var list = new List<ITransactionRollbackHandler>(actions.Length);
            foreach (string actionId in actions)
            {
                list.Add(new TuneTransactionRollbackHandler(
                    actionId,
                    isPortableProvider,
                    hkcuStore,
                    powerPlanStore,
                    visualFxStore,
                    elevatedExecutor));
            }
            return list;
        }

        public async Task<RollbackStepResult> RollbackAsync(TransactionRecord record, CancellationToken ct = default)
        {
            if (record == null)
                return new RollbackStepResult(false, "Missing transaction record.");

            if (record.ActionId == TuneConstants.PrivacyHkcuActionId)
            {
                try
                {
                    _hkcuStore.RestoreSnapshot(record.TargetId, record.BeforeState);
                    return new RollbackStepResult(true);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    return new RollbackStepResult(false, ex.Message);
                }
            }

            if (record.ActionId == TuneConstants.PowerPlanActionId)
            {
                if (record.BeforeState is not StateValue.Text guidText || !Guid.TryParse(guidText.Value, out Guid prevGuid) || prevGuid == Guid.Empty)
                    return new RollbackStepResult(false, "Missing or invalid previous Power Plan GUID.");

                return _powerPlanStore.SetActiveScheme(prevGuid)
                    ? new RollbackStepResult(true)
                    : new RollbackStepResult(false, "Failed to restore previous Windows Power Plan.");
            }

            if (record.ActionId == TuneConstants.VisualFxActionId)
            {
                return _visualFxStore.RestoreSnapshot(record.BeforeState)
                    ? new RollbackStepResult(true)
                    : new RollbackStepResult(false, "Failed to restore previous Visual Effects state.");
            }

            if (_isPortableProvider())
                return new RollbackStepResult(false, "Elevated Tune rollback is disabled in Portable mode.");

            if (record.AfterState == null)
                return new RollbackStepResult(false, "Missing recorded after-state for optimistic concurrency.");

            if (record.ActionId == BatchActionAllowlist.PrivacySystemTweakActionId)
            {
                if (!TuneCatalog.SystemPrivacyTweaks.ContainsKey(record.TargetId))
                    return new RollbackStepResult(false, "Unknown system privacy tweak.");

                string desired = record.BeforeState switch
                {
                    StateValue.Missing => TuneCatalog.MissingStateToken,
                    StateValue.Text txt => txt.Value,
                    _ => string.Empty
                };
                if (string.IsNullOrWhiteSpace(desired))
                    return new RollbackStepResult(false, "Unsupported privacy before-state.");

                var step = new BatchStep(
                    "rb1",
                    BatchActionAllowlist.PrivacySystemTweakActionId,
                    record.TargetId,
                    record.AfterState,
                    BuildParams(("tweakId", record.TargetId), ("mode", "restore"), ("desiredState", desired)));
                return await _elevatedExecutor(new[] { step }, ct).ConfigureAwait(false);
            }

            if (record.ActionId == BatchActionAllowlist.ServiceStartupTypeActionId)
            {
                if (HardcodedRedList.IsCriticalService(record.TargetId)
                    || !HardcodedRedList.ValidateTarget(RedListTargetKind.Service, record.TargetId).IsAllowed
                    || !TuneCatalog.IsCuratedSafeService(record.TargetId))
                {
                    return new RollbackStepResult(false, "Service is protected or outside curated safe catalog.");
                }

                if (record.BeforeState is not StateValue.Text prevStart || string.IsNullOrWhiteSpace(prevStart.Value))
                    return new RollbackStepResult(false, "Missing previous service startup type.");

                var step = new BatchStep(
                    "rb1",
                    BatchActionAllowlist.ServiceStartupTypeActionId,
                    record.TargetId,
                    record.AfterState,
                    BuildParams(("serviceName", record.TargetId), ("mode", "restore"), ("desiredState", prevStart.Value)));
                return await _elevatedExecutor(new[] { step }, ct).ConfigureAwait(false);
            }

            return new RollbackStepResult(false, "Unsupported Tune rollback action.");
        }

        private static IReadOnlyDictionary<string, JsonElement> BuildParams(params (string Key, object? Value)[] entries)
        {
            var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var (key, value) in entries)
                dict[key] = JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement.Clone();
            return dict;
        }

        private sealed class WindowsHkcuPrivacyStore : IHkcuPrivacyStore
        {
            public void RestoreSnapshot(string tweakId, StateValue beforeState)
            {
                if (!TuneSystemService.RestoreHkcuPrivacySnapshot(tweakId, beforeState, out string? error))
                    throw new InvalidOperationException(error ?? "Failed to restore HKCU privacy tweak.");
            }
        }

        private sealed class WindowsPowerPlanStore : IPowerPlanStore
        {
            public bool SetActiveScheme(Guid guid) => TuneSystemService.SetActivePowerScheme(guid);
        }

        private sealed class WindowsVisualFxStore : IVisualFxStore
        {
            public bool RestoreSnapshot(StateValue beforeState)
                => TuneSystemService.RestoreVisualEffectsSnapshot(beforeState, out _);
        }
    }
}
