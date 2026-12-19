using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;


namespace Tempo.Services.Optimization.Services
{
    /// <summary>Grouped restore: every service in the transaction
    /// returns to its recorded original startup type (delayed-auto
    /// included) through one batch / one UAC.</summary>
    public static class ServiceStateRestorers
    {
        public static IReadOnlyList<IStateRestorer> CreateAll(
            IServiceStore? store = null, BatchLauncher? batch = null)
            => new IStateRestorer[]
            {
                new ServiceStartupRestorer(
                    store ?? new WindowsServiceStore(),
                    batch ?? new BatchLauncher())
            };

        private sealed class ServiceStartupRestorer
            : IGroupedStateRestorer
        {
            private readonly IServiceStore _store;
            private readonly BatchLauncher _batch;

            internal ServiceStartupRestorer(IServiceStore store,
                BatchLauncher batch)
            {
                _store = store;
                _batch = batch;
            }

            public string ActionId =>
                BatchActionAllowlist.ServiceStartupTypeActionId;

            public string GroupKey => "services-startup";

            public async Task<RestoreEntryResult> RestoreAsync(
                StateChangeEntry entry, CancellationToken ct)
            {
                var results = await RestoreGroupAsync(Guid.Empty,
                    new[] { entry }, ct).ConfigureAwait(false);
                return results.TryGetValue(
                    entry.ActionId + "\n" + entry.TargetId,
                    out var result)
                    ? result
                    : new RestoreEntryResult(false, "No result.");
            }

            public async Task<IReadOnlyDictionary<string,
                    RestoreEntryResult>> RestoreGroupAsync(
                Guid transactionId,
                IReadOnlyList<StateChangeEntry> entries,
                CancellationToken ct)
            {
                var results = new Dictionary<string,
                    RestoreEntryResult>(StringComparer.Ordinal);
                var steps = new List<BatchStep>();
                int index = 0;
                foreach (var entry in entries)
                {
                    var service = ServiceCatalog.Find(entry.TargetId);
                    if (service == null
                        || entry.BeforeState is not StateValue.Text
                            before
                        || !ServiceStartupWire.TryParse(before.Value,
                            out _))
                    {
                        results[entry.ActionId + "\n" + entry.TargetId]
                            = new RestoreEntryResult(false,
                                "Unknown service or original state: "
                                + entry.TargetId);
                        continue;
                    }
                    StateValue expectedBefore = entry.AfterState
                        ?? LiveState(service.Name);
                    steps.Add(new BatchStep("r" + (++index),
                        entry.ActionId, entry.TargetId, expectedBefore,
                        ServiceBatchParameters.For(service.Name,
                            "restore", before.Value)));
                }
                if (steps.Count == 0)
                    return results;
                var outcome = await _batch.ExecuteStandaloneAsync(
                    transactionId, steps, requestRestorePoint: true,
                    "TxRestorePointBatch", ct).ConfigureAwait(false);
                if (outcome.Result == null)
                {
                    foreach (var step in steps)
                    {
                        results[step.ActionId + "\n" + step.TargetId]
                            = new RestoreEntryResult(false,
                                outcome.Error
                                ?? "Grouped rollback did not "
                                   + "complete: " + outcome.Status);
                    }
                    return results;
                }
                foreach (var step in outcome.Result.Steps)
                {
                    results[step.ActionId + "\n" + step.TargetId]
                        = step.Status == BatchStepStatus.Applied
                            ? new RestoreEntryResult(true)
                            : new RestoreEntryResult(false,
                                step.Error ?? step.ErrorCode
                                ?? "Rollback step " + step.Status);
                }
                return results;
            }

            private StateValue LiveState(string serviceName)
            {
                var snapshot = _store.Read(serviceName);
                return snapshot.Exists
                       && snapshot.StartupType != null
                    ? new StateValue.Text(ServiceStartupWire.ToWire(
                        snapshot.StartupType.Value))
                    : new StateValue.Missing();
            }
        }
    }
}
