using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace Tempo.Services.Elevation
{
    public enum BatchStepStatus
    {
        Applied,
        Failed,
        NotAttempted,
        Rejected
    }

    public enum RestorePointStatus
    {
        NotRequested,
        CreatedOrRecent,
        SkippedNotElevated,
        SkippedDisabled,
        Failed,
        DeferredToElevatedHelper
    }

    /// <summary>Typed state value. Missing means the value did not exist;
    /// restoring it deletes the value instead of writing a default.</summary>
    public abstract record StateValue
    {
        private StateValue() { }

        public sealed record Missing : StateValue;
        public sealed record Text(string Value) : StateValue;
        public sealed record DWord(uint Value) : StateValue;
        public sealed record Binary(string Base64) : StateValue;
        public sealed record MultiText(IReadOnlyList<string> Values) : StateValue;
    }

    public sealed record RestorePointOutcome(
        RestorePointStatus Status,
        long? SequenceNumber = null,
        string? Warning = null);

    public interface IRestorePointService
    {
        RestorePointOutcome TryBegin(string description);
        void TryEnd(long sequenceNumber);
    }

    public sealed record BatchStep(
        string StepId,
        string ActionId,
        string TargetId,
        StateValue ExpectedBefore,
        IReadOnlyDictionary<string, JsonElement> Parameters);

    public sealed record BatchPlan(
        Guid PlanId,
        Guid TransactionId,
        DateTimeOffset CreatedUtc,
        DateTimeOffset ExpiresUtc,
        bool RequestRestorePoint,
        string RestorePointDescriptionKey,
        IReadOnlyList<BatchStep> Steps);

    public sealed record BatchStepResult(
        string StepId,
        string ActionId,
        string TargetId,
        BatchStepStatus Status,
        StateValue? Before,
        StateValue? After,
        string? ErrorCode,
        string? Error);

    public sealed record BatchResult(
        Guid PlanId,
        Guid TransactionId,
        RestorePointOutcome RestorePoint,
        IReadOnlyList<BatchStepResult> Steps,
        DateTimeOffset StartedUtc,
        DateTimeOffset CompletedUtc);

    /// <summary>
    /// Strict JSON contract between the interactive app and the elevated
    /// batch helper. Parsing rejects unknown fields, wrong JSON types,
    /// duplicate properties, oversized plans, nested parameter structures,
    /// and unsupported schemas.
    /// </summary>
    public static class BatchPlanContract
    {
        public const int CurrentSchemaVersion = 1;
        public const int MaxPlanBytes = 256 * 1024;
        public const int MaxSteps = 64;
        public static readonly TimeSpan MaxPlanLifetime = TimeSpan.FromMinutes(5);

        private static readonly JsonDocumentOptions StrictJsonOptions = new()
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 16
        };

        private static readonly string[] PlanFields =
        {
            "schemaVersion", "planId", "transactionId", "createdUtc",
            "expiresUtc", "requestRestorePoint",
            "restorePointDescriptionKey", "steps"
        };

        private static readonly string[] StepFields =
        {
            "stepId", "actionId", "targetId", "expectedBefore", "parameters"
        };

        private static readonly string[] ResultFields =
        {
            "schemaVersion", "planId", "transactionId", "restorePoint",
            "steps", "startedUtc", "completedUtc"
        };

        private static readonly string[] StepResultFields =
        {
            "stepId", "actionId", "targetId", "status", "before", "after",
            "errorCode", "error"
        };

        public static byte[] SerializePlan(BatchPlan plan)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteNumber("schemaVersion", CurrentSchemaVersion);
                writer.WriteString("planId", plan.PlanId.ToString("N"));
                writer.WriteString("transactionId", plan.TransactionId.ToString("N"));
                writer.WriteString("createdUtc", plan.CreatedUtc);
                writer.WriteString("expiresUtc", plan.ExpiresUtc);
                writer.WriteBoolean("requestRestorePoint", plan.RequestRestorePoint);
                writer.WriteString("restorePointDescriptionKey", plan.RestorePointDescriptionKey);
                writer.WriteStartArray("steps");
                foreach (var step in plan.Steps)
                {
                    writer.WriteStartObject();
                    writer.WriteString("stepId", step.StepId);
                    writer.WriteString("actionId", step.ActionId);
                    writer.WriteString("targetId", step.TargetId);
                    writer.WritePropertyName("expectedBefore");
                    WriteStateValue(writer, step.ExpectedBefore);
                    writer.WriteStartObject("parameters");
                    foreach (var parameter in step.Parameters)
                    {
                        writer.WritePropertyName(parameter.Key);
                        parameter.Value.WriteTo(writer);
                    }
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            return stream.ToArray();
        }

        public static bool TryParsePlan(byte[] bytes, out BatchPlan? plan, out string error)
        {
            plan = null;
            error = string.Empty;
            if (bytes == null || bytes.Length == 0 || bytes.Length > MaxPlanBytes)
            {
                error = "Plan size out of bounds.";
                return false;
            }
            try
            {
                using var document = JsonDocument.Parse(bytes, StrictJsonOptions);
                var root = document.RootElement;
                if (!HasExactFields(root, PlanFields, out error))
                    return false;
                if (!TryReadSchemaVersion(root, out error))
                    return false;
                if (!TryReadGuid(root, "planId", out var planId, out error)
                    || !TryReadGuid(root, "transactionId", out var txId, out error)
                    || !TryReadDate(root, "createdUtc", out var created, out error)
                    || !TryReadDate(root, "expiresUtc", out var expires, out error))
                    return false;
                if (expires <= created || expires - created > MaxPlanLifetime)
                {
                    error = "Plan lifetime out of bounds.";
                    return false;
                }
                var requestElement = root.GetProperty("requestRestorePoint");
                if (requestElement.ValueKind != JsonValueKind.True
                    && requestElement.ValueKind != JsonValueKind.False)
                {
                    error = "requestRestorePoint must be a boolean.";
                    return false;
                }
                if (!TryReadString(root, "restorePointDescriptionKey", out var descriptionKey, out error))
                    return false;
                var stepsElement = root.GetProperty("steps");
                if (stepsElement.ValueKind != JsonValueKind.Array
                    || stepsElement.GetArrayLength() > MaxSteps)
                {
                    error = "Plan steps out of bounds.";
                    return false;
                }
                var steps = new List<BatchStep>();
                foreach (var stepElement in stepsElement.EnumerateArray())
                {
                    if (!TryParseStep(stepElement, out var step, out error))
                        return false;
                    steps.Add(step!);
                }
                plan = new BatchPlan(planId, txId, created, expires,
                    requestElement.GetBoolean(), descriptionKey, steps);
                return true;
            }
            catch (JsonException)
            {
                error = "Plan is not valid JSON.";
                return false;
            }
        }

        public static byte[] SerializeResult(BatchResult result)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteNumber("schemaVersion", CurrentSchemaVersion);
                writer.WriteString("planId", result.PlanId.ToString("N"));
                writer.WriteString("transactionId", result.TransactionId.ToString("N"));
                writer.WriteStartObject("restorePoint");
                writer.WriteString("status", result.RestorePoint.Status.ToString());
                if (result.RestorePoint.SequenceNumber.HasValue)
                    writer.WriteNumber("sequenceNumber", result.RestorePoint.SequenceNumber.Value);
                else
                    writer.WriteNull("sequenceNumber");
                if (result.RestorePoint.Warning == null)
                    writer.WriteNull("warning");
                else
                    writer.WriteString("warning", result.RestorePoint.Warning);
                writer.WriteEndObject();
                writer.WriteStartArray("steps");
                foreach (var step in result.Steps)
                {
                    writer.WriteStartObject();
                    writer.WriteString("stepId", step.StepId);
                    writer.WriteString("actionId", step.ActionId);
                    writer.WriteString("targetId", step.TargetId);
                    writer.WriteString("status", step.Status.ToString());
                    writer.WritePropertyName("before");
                    if (step.Before == null) writer.WriteNullValue();
                    else WriteStateValue(writer, step.Before);
                    writer.WritePropertyName("after");
                    if (step.After == null) writer.WriteNullValue();
                    else WriteStateValue(writer, step.After);
                    if (step.ErrorCode == null) writer.WriteNull("errorCode");
                    else writer.WriteString("errorCode", step.ErrorCode);
                    if (step.Error == null) writer.WriteNull("error");
                    else writer.WriteString("error", step.Error);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteString("startedUtc", result.StartedUtc);
                writer.WriteString("completedUtc", result.CompletedUtc);
                writer.WriteEndObject();
            }
            return stream.ToArray();
        }

        public static bool TryParseResult(byte[] bytes, out BatchResult? result, out string error)
        {
            result = null;
            error = string.Empty;
            if (bytes == null || bytes.Length == 0 || bytes.Length > MaxPlanBytes)
            {
                error = "Result size out of bounds.";
                return false;
            }
            try
            {
                using var document = JsonDocument.Parse(bytes, StrictJsonOptions);
                var root = document.RootElement;
                if (!HasExactFields(root, ResultFields, out error))
                    return false;
                if (!TryReadSchemaVersion(root, out error))
                    return false;
                if (!TryReadGuid(root, "planId", out var planId, out error)
                    || !TryReadGuid(root, "transactionId", out var txId, out error)
                    || !TryReadDate(root, "startedUtc", out var started, out error)
                    || !TryReadDate(root, "completedUtc", out var completed, out error))
                    return false;
                var rp = root.GetProperty("restorePoint");
                if (!HasExactFields(rp, new[] { "status", "sequenceNumber", "warning" }, out error))
                    return false;
                if (!TryReadString(rp, "status", out var rpStatus, out error)
                    || !Enum.TryParse<RestorePointStatus>(rpStatus, false, out var restoreStatus)
                    || Enum.GetName(restoreStatus) != rpStatus
                    || restoreStatus == RestorePointStatus.DeferredToElevatedHelper)
                {
                    error = "Invalid restore point status.";
                    return false;
                }
                long? sequence = null;
                var sequenceElement = rp.GetProperty("sequenceNumber");
                if (sequenceElement.ValueKind == JsonValueKind.Number)
                {
                    if (!sequenceElement.TryGetInt64(out long value))
                    {
                        error = "Invalid restore point sequence.";
                        return false;
                    }
                    sequence = value;
                }
                else if (sequenceElement.ValueKind != JsonValueKind.Null)
                {
                    error = "Invalid restore point sequence.";
                    return false;
                }
                if (!TryReadNullableString(rp, "warning", out var warning, out error))
                    return false;
                var stepsElement = root.GetProperty("steps");
                if (stepsElement.ValueKind != JsonValueKind.Array
                    || stepsElement.GetArrayLength() > MaxSteps)
                {
                    error = "Result steps out of bounds.";
                    return false;
                }
                var steps = new List<BatchStepResult>();
                foreach (var stepElement in stepsElement.EnumerateArray())
                {
                    if (!HasExactFields(stepElement, StepResultFields, out error))
                        return false;
                    if (!TryReadString(stepElement, "stepId", out var stepId, out error)
                        || !TryReadString(stepElement, "actionId", out var actionId, out error)
                        || !TryReadString(stepElement, "targetId", out var targetId, out error)
                        || !TryReadString(stepElement, "status", out var statusText, out error)
                        || !Enum.TryParse<BatchStepStatus>(statusText, false, out var status)
                        || Enum.GetName(status) != statusText
                        || !TryReadNullableString(stepElement, "errorCode", out var errorCode, out error)
                        || !TryReadNullableString(stepElement, "error", out var stepError, out error))
                    {
                        if (error.Length == 0)
                            error = "Invalid step result status.";
                        return false;
                    }
                    if (!TryReadNullableState(stepElement.GetProperty("before"), out var before, out error)
                        || !TryReadNullableState(stepElement.GetProperty("after"), out var after, out error))
                        return false;
                    steps.Add(new BatchStepResult(stepId, actionId, targetId,
                        status, before, after, errorCode, stepError));
                }
                result = new BatchResult(planId, txId,
                    new RestorePointOutcome(restoreStatus, sequence, warning),
                    steps, started, completed);
                return true;
            }
            catch (JsonException)
            {
                error = "Result is not valid JSON.";
                return false;
            }
        }

        internal static bool StateValuesEqual(StateValue? left, StateValue? right)
        {
            if (left == null || right == null)
                return left == null && right == null;
            return (left, right) switch
            {
                (StateValue.Missing, StateValue.Missing) => true,
                (StateValue.Text a, StateValue.Text b) => a.Value == b.Value,
                (StateValue.DWord a, StateValue.DWord b) => a.Value == b.Value,
                (StateValue.Binary a, StateValue.Binary b) => a.Base64 == b.Base64,
                (StateValue.MultiText a, StateValue.MultiText b) => a.Values.SequenceEqual(b.Values),
                _ => false
            };
        }

        private static bool TryParseStep(JsonElement element, out BatchStep? step, out string error)
        {
            step = null;
            if (!HasExactFields(element, StepFields, out error))
                return false;
            if (!TryReadString(element, "stepId", out var stepId, out error)
                || !TryReadString(element, "actionId", out var actionId, out error)
                || !TryReadString(element, "targetId", out var targetId, out error))
                return false;
            if (!TryReadState(element.GetProperty("expectedBefore"), out var expectedBefore, out error))
                return false;
            var parametersElement = element.GetProperty("parameters");
            if (parametersElement.ValueKind != JsonValueKind.Object)
            {
                error = "Step parameters must be an object.";
                return false;
            }
            var parameters = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in parametersElement.EnumerateObject())
            {
                if (parameters.ContainsKey(property.Name))
                {
                    error = "Duplicate step parameter.";
                    return false;
                }
                if (property.Value.ValueKind == JsonValueKind.Object
                    || property.Value.ValueKind == JsonValueKind.Array)
                {
                    error = "Step parameters must be primitive values.";
                    return false;
                }
                parameters[property.Name] = property.Value.Clone();
            }
            step = new BatchStep(stepId, actionId, targetId, expectedBefore!, parameters);
            return true;
        }

        internal static void WriteStateValue(Utf8JsonWriter writer, StateValue value)
        {
            writer.WriteStartObject();
            switch (value)
            {
                case StateValue.Missing:
                    writer.WriteString("kind", "missing");
                    break;
                case StateValue.Text text:
                    writer.WriteString("kind", "text");
                    writer.WriteString("value", text.Value);
                    break;
                case StateValue.DWord dword:
                    writer.WriteString("kind", "dword");
                    writer.WriteNumber("value", dword.Value);
                    break;
                case StateValue.Binary binary:
                    writer.WriteString("kind", "binary");
                    writer.WriteString("value", binary.Base64);
                    break;
                case StateValue.MultiText multi:
                    writer.WriteString("kind", "multiText");
                    writer.WriteStartArray("values");
                    foreach (string item in multi.Values)
                        writer.WriteStringValue(item);
                    writer.WriteEndArray();
                    break;
                default:
                    throw new InvalidOperationException("Unknown StateValue kind.");
            }
            writer.WriteEndObject();
        }

        internal static bool TryReadNullableState(JsonElement element, out StateValue? value, out string error)
        {
            value = null;
            error = string.Empty;
            if (element.ValueKind == JsonValueKind.Null)
                return true;
            return TryReadState(element, out value, out error);
        }

        internal static bool TryReadState(JsonElement element, out StateValue? value, out string error)
        {
            value = null;
            error = string.Empty;
            if (element.ValueKind != JsonValueKind.Object
                || !element.TryGetProperty("kind", out var kindElement)
                || kindElement.ValueKind != JsonValueKind.String)
            {
                error = "Invalid state value.";
                return false;
            }
            string kind = kindElement.GetString() ?? string.Empty;
            switch (kind)
            {
                case "missing":
                    if (!HasExactFields(element, new[] { "kind" }, out error))
                        return false;
                    value = new StateValue.Missing();
                    return true;
                case "text":
                case "binary":
                    if (!HasExactFields(element, new[] { "kind", "value" }, out error)
                        || !TryReadString(element, "value", out var text, out error))
                        return false;
                    if (kind == "binary")
                    {
                        try { Convert.FromBase64String(text); }
                        catch (FormatException)
                        {
                            error = "Invalid binary state value.";
                            return false;
                        }
                        value = new StateValue.Binary(text);
                    }
                    else
                    {
                        value = new StateValue.Text(text);
                    }
                    return true;
                case "dword":
                    if (!HasExactFields(element, new[] { "kind", "value" }, out error))
                        return false;
                    var dwordElement = element.GetProperty("value");
                    if (dwordElement.ValueKind != JsonValueKind.Number
                        || !dwordElement.TryGetUInt32(out uint dword))
                    {
                        error = "Invalid dword state value.";
                        return false;
                    }
                    value = new StateValue.DWord(dword);
                    return true;
                case "multiText":
                    if (!HasExactFields(element, new[] { "kind", "values" }, out error))
                        return false;
                    var valuesElement = element.GetProperty("values");
                    if (valuesElement.ValueKind != JsonValueKind.Array
                        || valuesElement.GetArrayLength() > 256)
                    {
                        error = "Invalid multiText state value.";
                        return false;
                    }
                    var values = new List<string>();
                    foreach (var item in valuesElement.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String)
                        {
                            error = "Invalid multiText state value.";
                            return false;
                        }
                        values.Add(item.GetString() ?? string.Empty);
                    }
                    value = new StateValue.MultiText(values);
                    return true;
                default:
                    error = "Unknown state value kind.";
                    return false;
            }
        }

        private static bool HasExactFields(JsonElement element, string[] fields, out string error)
        {
            error = string.Empty;
            if (element.ValueKind != JsonValueKind.Object)
            {
                error = "Expected a JSON object.";
                return false;
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                {
                    error = "Duplicate field: " + property.Name;
                    return false;
                }
                if (!fields.Contains(property.Name, StringComparer.Ordinal))
                {
                    error = "Unknown field: " + property.Name;
                    return false;
                }
            }
            if (seen.Count != fields.Length)
            {
                error = "Missing required field.";
                return false;
            }
            return true;
        }

        private static bool TryReadSchemaVersion(JsonElement root, out string error)
        {
            error = string.Empty;
            var element = root.GetProperty("schemaVersion");
            if (element.ValueKind != JsonValueKind.Number
                || !element.TryGetInt32(out int version)
                || version != CurrentSchemaVersion)
            {
                error = "Unsupported batch schema version.";
                return false;
            }
            return true;
        }

        private static bool TryReadGuid(JsonElement root, string field, out Guid value, out string error)
        {
            value = Guid.Empty;
            error = string.Empty;
            if (!TryReadString(root, field, out var text, out error)
                || !ElevatedIpcChannel.TryParseCorrelationId(text, out value))
            {
                error = "Invalid GUID field: " + field;
                return false;
            }
            return true;
        }

        private static bool TryReadDate(JsonElement root, string field, out DateTimeOffset value, out string error)
        {
            value = default;
            error = string.Empty;
            if (!TryReadString(root, field, out var text, out error)
                || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out value))
            {
                error = "Invalid date field: " + field;
                return false;
            }
            return true;
        }

        private static bool TryReadString(JsonElement root, string field, out string value, out string error)
        {
            value = string.Empty;
            error = string.Empty;
            var element = root.GetProperty(field);
            if (element.ValueKind != JsonValueKind.String)
            {
                error = "Field must be a string: " + field;
                return false;
            }
            value = element.GetString() ?? string.Empty;
            if (value.Length > 4096)
            {
                error = "Field too long: " + field;
                return false;
            }
            return true;
        }

        private static bool TryReadNullableString(JsonElement root, string field, out string? value, out string error)
        {
            value = null;
            error = string.Empty;
            var element = root.GetProperty(field);
            if (element.ValueKind == JsonValueKind.Null)
                return true;
            if (!TryReadString(root, field, out var text, out error))
                return false;
            value = text;
            return true;
        }

        internal static string Sha256Hex(byte[] bytes)
        {
            byte[] hash = SHA256.HashData(bytes);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        internal static bool IsSha256Hex(string? text)
        {
            if (text == null || text.Length != 64)
                return false;
            foreach (char c in text)
            {
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                if (!hex)
                    return false;
            }
            return true;
        }
    }
}
