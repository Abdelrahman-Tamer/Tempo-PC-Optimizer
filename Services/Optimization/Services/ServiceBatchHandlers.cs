using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;

namespace Tempo.Services.Optimization.Services
{
    /// <summary>
    /// The single Slice 6 elevated action, approved by the user
    /// 2026-12-19: services.startup-type.set. Target is a closed
    /// catalog service name — no free service name, no registry
    /// path. Apply writes Manual only (never Disabled, never stops
    /// a running service; effective after restart). Restore writes
    /// only the recorded original from the closed enum
    /// {automatic, automatic-delayed, manual, disabled} — Boot and
    /// System can never be written. CaptureBefore reads the live
    /// startup type so optimistic concurrency is real.
    /// </summary>
    internal sealed class ServiceStartupBatchHandler
        : IBatchActionHandler
    {
        private readonly IServiceStore _store;

        internal ServiceStartupBatchHandler(IServiceStore? store = null)
            => _store = store ?? new WindowsServiceStore();

        public string ActionId =>
            BatchActionAllowlist.ServiceStartupTypeActionId;

        public bool ValidateParameters(BatchStep step, out string error)
        {
            error = string.Empty;
            var service = ServiceCatalog.Find(step.TargetId);
            if (service == null)
            {
                error = "Unknown service target.";
                return false;
            }
            if (step.Parameters.Count != 3
                || !step.Parameters.TryGetValue("serviceName",
                    out var serviceName)
                || !step.Parameters.TryGetValue("mode", out var mode)
                || !step.Parameters.TryGetValue("desiredState",
                    out var desired))
            {
                error = "Parameters must be exactly serviceName, "
                    + "mode, desiredState.";
                return false;
            }
            if (serviceName.ValueKind != JsonValueKind.String
                || serviceName.GetString() != service.Name
                || mode.ValueKind != JsonValueKind.String
                || desired.ValueKind != JsonValueKind.String)
            {
                error = "Parameter types do not match the schema.";
                return false;
            }
            string modeText = mode.GetString() ?? string.Empty;
            if (modeText != "apply" && modeText != "restore")
            {
                error = "Mode must be apply or restore.";
                return false;
            }
            string desiredText = desired.GetString() ?? string.Empty;
            if (modeText == "apply" && desiredText != "manual")
            {
                error = "Apply writes Manual only.";
                return false;
            }
            if (!ServiceStartupWire.TryParse(desiredText, out _))
            {
                error = "Desired startup type is outside the "
                    + "closed enum.";
                return false;
            }
            if (step.ExpectedBefore is StateValue.Text expected)
            {
                if (!ServiceStartupWire.TryParse(expected.Value, out _))
                {
                    error = "ExpectedBefore is outside the closed "
                        + "enum.";
                    return false;
                }
            }
            else if (step.ExpectedBefore is not StateValue.Missing)
            {
                error = "ExpectedBefore must be Missing or a "
                    + "startup type.";
                return false;
            }
            return true;
        }

        public StateValue CaptureBefore(BatchStep step)
        {
            var service = ServiceCatalog.Find(step.TargetId)
                ?? throw new BatchStepException("unknown-service",
                    "Unknown service target.");
            var snapshot = _store.Read(service.Name);
            if (!snapshot.Exists)
                return new StateValue.Missing();
            if (snapshot.StartupType == null)
            {
                throw new BatchStepException("unknown-startup-type",
                    "Service startup type is Boot/System/unknown "
                    + "and is never touched: " + service.Name);
            }
            return new StateValue.Text(
                ServiceStartupWire.ToWire(snapshot.StartupType.Value));
        }

        public StateValue Apply(BatchStep step)
        {
            var service = ServiceCatalog.Find(step.TargetId)
                ?? throw new BatchStepException("unknown-service",
                    "Unknown service target.");
            string mode = step.Parameters["mode"].GetString()
                ?? string.Empty;
            string desiredText = step.Parameters["desiredState"]
                .GetString() ?? string.Empty;
            if (mode == "apply" && desiredText != "manual")
            {
                throw new BatchStepException("invalid-desired-state",
                    "Apply writes Manual only.");
            }
            if (!ServiceStartupWire.TryParse(desiredText,
                    out var desired))
            {
                throw new BatchStepException("invalid-desired-state",
                    "Desired startup type is outside the closed "
                    + "enum.");
            }
            var snapshot = _store.Read(service.Name);
            if (!snapshot.Exists)
            {
                throw new BatchStepException("not-installed",
                    "Service is not installed: " + service.Name);
            }
            if (snapshot.StartupType == null)
            {
                throw new BatchStepException("unknown-startup-type",
                    "Service startup type is Boot/System/unknown "
                    + "and is never touched: " + service.Name);
            }
            _store.SetStartupType(service.Name, desired);
            return CaptureBefore(step);
        }
    }

    internal static class ServiceBatchParameters
    {
        internal static IReadOnlyDictionary<string, JsonElement> For(
            string serviceName, string mode, string desiredState)
        {
            JsonElement Element(string json)
                => JsonDocument.Parse(json).RootElement.Clone();
            return new Dictionary<string, JsonElement>(
                StringComparer.Ordinal)
            {
                ["serviceName"] = Element(
                    JsonSerializer.Serialize(serviceName)),
                ["mode"] = Element(JsonSerializer.Serialize(mode)),
                ["desiredState"] = Element(
                    JsonSerializer.Serialize(desiredState))
            };
        }
    }

    public static class ServiceBatchHandlers
    {
        public static IReadOnlyList<IBatchActionHandler> Create(
            IServiceStore? store = null)
            => new IBatchActionHandler[]
            {
                new ServiceStartupBatchHandler(store)
            };
    }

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
