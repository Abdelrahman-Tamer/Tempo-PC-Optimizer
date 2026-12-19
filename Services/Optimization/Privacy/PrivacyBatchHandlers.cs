using System;
using System.Collections.Generic;
using System.Text.Json;
using Tempo.Services.Elevation;
using Tempo.Services.Optimization.Transactions;

namespace Tempo.Services.Optimization.Privacy
{
    /// <summary>
    /// The single Slice 5 elevated action, approved by the user
    /// 2026-12-19: privacy.system-tweak.set. Target is a closed
    /// 3-value enum (telemetry / delivery-optimization /
    /// activity-history); registry paths, value names, and kinds are
    /// derived from the hardcoded catalog inside the helper — the
    /// plan carries no free path, name, or kind. Apply values are
    /// fixed (AllowTelemetry=1 never 0, DODownloadMode=0,
    /// Publish/UploadUserActivities=0); restore writes only Missing
    /// (delete) or a documented in-range original. CaptureBefore
    /// reads the live state so optimistic concurrency is real: a
    /// value changed between preview and UAC rejects the step.
    /// </summary>
    internal sealed class SystemTweakBatchHandler : IBatchActionHandler
    {
        private readonly ITweakRegistryStore _store;

        internal SystemTweakBatchHandler(ITweakRegistryStore? store = null)
            => _store = store ?? new WindowsTweakRegistryStore();

        public string ActionId =>
            BatchActionAllowlist.PrivacySystemTweakActionId;

        public bool ValidateParameters(BatchStep step, out string error)
        {
            error = string.Empty;
            var tweak = TweakCatalog.FindSystem(step.TargetId);
            if (tweak == null)
            {
                error = "Unknown system tweak target.";
                return false;
            }
            if (step.Parameters.Count != 3
                || !step.Parameters.TryGetValue("tweakId", out var tweakId)
                || !step.Parameters.TryGetValue("mode", out var mode)
                || !step.Parameters.TryGetValue("desiredState",
                    out var desired))
            {
                error = "Parameters must be exactly tweakId, mode, "
                    + "desiredState.";
                return false;
            }
            if (tweakId.ValueKind != JsonValueKind.String
                || tweakId.GetString() != tweak.Id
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
            if (!TweakSnapshotCodec.TryDecode(desired.GetString(),
                    out var desiredValues)
                || !TweakSnapshotCodec.ValidateDesired(tweak,
                    desiredValues, modeText == "apply", out error))
            {
                if (error.Length == 0)
                    error = "Desired state is not a valid snapshot.";
                return false;
            }
            // ExpectedBefore must also be a closed-schema snapshot
            // (Missing, or in-range values) so a plan cannot smuggle
            // arbitrary state through the concurrency check.
            if (step.ExpectedBefore is StateValue.Text)
            {
                Dictionary<string, string?> expected;
                try
                {
                    expected = TweakSnapshotCodec.FromState(tweak,
                        step.ExpectedBefore);
                }
                catch (InvalidOperationException)
                {
                    error = "ExpectedBefore is not a valid snapshot.";
                    return false;
                }
                if (!TweakSnapshotCodec.ValidateDesired(tweak, expected,
                        applyMode: false, out error))
                    return false;
            }
            else if (step.ExpectedBefore is not StateValue.Missing)
            {
                error = "ExpectedBefore must be Missing or a snapshot.";
                return false;
            }
            return true;
        }

        public StateValue CaptureBefore(BatchStep step)
        {
            var tweak = TweakCatalog.FindSystem(step.TargetId)
                ?? throw new BatchStepException("unknown-tweak",
                    "Unknown system tweak target.");
            return ReadSnapshot(tweak).ToStateValue();
        }

        public StateValue Apply(BatchStep step)
        {
            var tweak = TweakCatalog.FindSystem(step.TargetId)
                ?? throw new BatchStepException("unknown-tweak",
                    "Unknown system tweak target.");
            string mode = step.Parameters["mode"].GetString()
                ?? string.Empty;
            string error = string.Empty;
            if (!TweakSnapshotCodec.TryDecode(
                    step.Parameters["desiredState"].GetString(),
                    out var desired)
                || !TweakSnapshotCodec.ValidateDesired(tweak, desired,
                    mode == "apply", out error))
            {
                throw new BatchStepException("invalid-desired-state",
                    error.Length == 0
                        ? "Desired state is not a valid snapshot."
                        : error);
            }
            foreach (var spec in tweak.Values)
            {
                _store.Write(spec.Hive, spec.SubKey, spec.Name,
                    desired[spec.Name]);
            }
            return ReadSnapshot(tweak).ToStateValue();
        }

        private TweakSnapshot ReadSnapshot(PrivacyTweak tweak)
        {
            var values = new Dictionary<string, string?>(
                StringComparer.Ordinal);
            foreach (var spec in tweak.Values)
            {
                values[spec.Name] = _store.Read(spec.Hive, spec.SubKey,
                    spec.Name);
            }
            return new TweakSnapshot(tweak, values);
        }
    }

    public static class PrivacyBatchHandlers
    {
        public static IReadOnlyList<IBatchActionHandler> Create(
            ITweakRegistryStore? store = null)
            => new IBatchActionHandler[]
            {
                new SystemTweakBatchHandler(store)
            };
    }
}
