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

}
