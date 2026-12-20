using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tempo.Services.Elevation;

namespace Tempo.Services.Optimization.Transactions
{
    /// <summary>
    /// Persistent rollback ledger stored at %LocalAppData%\Tempo\restore-ledger.json
    /// (with injectable path for tests). Guarantees atomic writes (temp + flush +
    /// replace), corruption quarantine, reverse-chronological history, and
    /// reverse-order idempotent rollback via pluggable handlers.
    /// </summary>
    public sealed class OptimizationTransactionEngine : IDisposable
    {
        public const int CurrentSchemaVersion = 1;

        private static readonly JsonDocumentOptions StrictJsonOptions = new()
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 16
        };

        private readonly string _ledgerPath;
        private readonly Dictionary<string, ITransactionRollbackHandler> _handlers;
        private readonly Func<DateTimeOffset> _clock;
        private readonly SemaphoreSlim _gate = new(1, 1);

        private bool _loaded;
        private List<TransactionRecord> _records = new();

        public OptimizationTransactionEngine(
            string? ledgerFilePath = null,
            IEnumerable<ITransactionRollbackHandler>? rollbackHandlers = null,
            Func<DateTimeOffset>? clock = null)
        {
            _ledgerPath = string.IsNullOrWhiteSpace(ledgerFilePath)
                ? GetDefaultLedgerPath()
                : Path.GetFullPath(ledgerFilePath.Trim());
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            _handlers = new Dictionary<string, ITransactionRollbackHandler>(StringComparer.Ordinal);
            if (rollbackHandlers != null)
            {
                foreach (var handler in rollbackHandlers)
                {
                    if (handler != null && !string.IsNullOrWhiteSpace(handler.ActionId))
                        _handlers[handler.ActionId] = handler;
                }
            }
        }

        public string LedgerFilePath => _ledgerPath;

        public LedgerLoadDiagnostics LastLoadDiagnostics { get; private set; } = new(false);

        public static string GetDefaultLedgerPath()
            => Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Tempo",
                "restore-ledger.json");

        public void RegisterHandler(ITransactionRollbackHandler handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            if (string.IsNullOrWhiteSpace(handler.ActionId))
                throw new ArgumentException("Handler ActionId cannot be empty.", nameof(handler));
            _handlers[handler.ActionId] = handler;
        }

        public async Task<TransactionRecord> RecordAsync(
            TransactionRecord record,
            CancellationToken ct = default)
        {
            var recorded = await RecordBatchAsync(new[] { record }, ct).ConfigureAwait(false);
            return recorded[0];
        }

        public async Task<IReadOnlyList<TransactionRecord>> RecordBatchAsync(
            IEnumerable<TransactionRecord> records,
            CancellationToken ct = default)
        {
            if (records == null) throw new ArgumentNullException(nameof(records));
            var incoming = records.ToList();
            if (incoming.Count == 0)
                return Array.Empty<TransactionRecord>();

            var seenIncomingIds = new HashSet<Guid>();
            foreach (var rec in incoming)
            {
                ValidateNewRecord(rec);
                if (!seenIncomingIds.Add(rec.TransactionId))
                    throw new ArgumentException($"Duplicate TransactionId in batch: {rec.TransactionId}");
            }

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureLoadedLocked();
                var existingIds = _records.Select(r => r.TransactionId).ToHashSet();
                foreach (var rec in incoming)
                {
                    if (existingIds.Contains(rec.TransactionId))
                        throw new InvalidOperationException($"TransactionId already recorded: {rec.TransactionId}");
                }

                var updated = new List<TransactionRecord>(_records.Count + incoming.Count);
                updated.AddRange(_records);
                updated.AddRange(incoming);
                PersistLocked(updated);
                _records = updated;
                return incoming;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<IReadOnlyList<TransactionRecord>> GetHistoryAsync(CancellationToken ct = default)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureLoadedLocked();
                return OrderReverseChronological(_records);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<IReadOnlyList<TransactionRecord>> GetActiveHistoryAsync(CancellationToken ct = default)
        {
            var all = await GetHistoryAsync(ct).ConfigureAwait(false);
            return all.Where(r => r.Status != TransactionRecordStatus.Restored).ToList();
        }

        public async Task<IReadOnlyList<TransactionRecord>> GetRestoredHistoryAsync(CancellationToken ct = default)
        {
            var all = await GetHistoryAsync(ct).ConfigureAwait(false);
            return all.Where(r => r.Status == TransactionRecordStatus.Restored).ToList();
        }

        public async Task<RollbackExecutionResult> RollbackAsync(
            Guid transactionId,
            CancellationToken ct = default)
        {
            if (transactionId == Guid.Empty)
                return EmptyResult(RollbackOperationStatus.NotFound, "TransactionId cannot be empty.");

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureLoadedLocked();
                int index = _records.FindIndex(r => r.TransactionId == transactionId);
                if (index < 0)
                    return EmptyResult(RollbackOperationStatus.NotFound, "Transaction record not found.");

                return await ExecuteRollbackCoreLockedAsync(new[] { index }, isSingle: true, ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<RollbackExecutionResult> RollbackGroupAsync(
            Guid batchGroupId,
            CancellationToken ct = default)
        {
            if (batchGroupId == Guid.Empty)
                return EmptyResult(RollbackOperationStatus.NotFound, "BatchGroupId cannot be empty.");

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureLoadedLocked();
                var indices = GetReverseOrderIndicesLocked(r => r.BatchGroupId == batchGroupId);
                if (indices.Count == 0)
                    return EmptyResult(RollbackOperationStatus.NotFound, "No transactions found for batch group.");

                return await ExecuteRollbackCoreLockedAsync(indices, isSingle: false, ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<RollbackExecutionResult> RollbackAllAsync(CancellationToken ct = default)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureLoadedLocked();
                var indices = GetReverseOrderIndicesLocked(_ => true);
                if (indices.Count == 0)
                    return EmptyResult(RollbackOperationStatus.NothingToRollback, "Ledger is empty.");

                return await ExecuteRollbackCoreLockedAsync(indices, isSingle: false, ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<RollbackExecutionResult> ExecuteRollbackCoreLockedAsync(
            IReadOnlyList<int> reverseOrderIndices,
            bool isSingle,
            CancellationToken ct)
        {
            int restoredCount = 0;
            int failedCount = 0;
            int skippedNotReversible = 0;
            int skippedAlreadyRestored = 0;
            var restoredIds = new List<Guid>();
            var failedIds = new List<Guid>();
            string? firstError = null;
            bool dirty = false;

            try
            {
                foreach (int idx in reverseOrderIndices)
                {
                    ct.ThrowIfCancellationRequested();
                    var record = _records[idx];

                    if (record.Status == TransactionRecordStatus.Restored)
                    {
                        skippedAlreadyRestored++;
                        continue;
                    }

                    if (!record.IsReversible)
                    {
                        skippedNotReversible++;
                        continue;
                    }

                    if (!_handlers.TryGetValue(record.ActionId, out var handler))
                    {
                        string msg = "No rollback handler registered for action: " + record.ActionId;
                        firstError ??= msg;
                        _records[idx] = record with
                        {
                            Status = TransactionRecordStatus.RestoreFailed,
                            ErrorMessage = msg
                        };
                        dirty = true;
                        failedCount++;
                        failedIds.Add(record.TransactionId);
                        continue;
                    }

                    RollbackStepResult stepResult;
                    try
                    {
                        stepResult = await handler.RollbackAsync(record, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        stepResult = new RollbackStepResult(false, ex.Message);
                    }

                    if (stepResult.Succeeded)
                    {
                        _records[idx] = record with
                        {
                            Status = TransactionRecordStatus.Restored,
                            RestoredAtUtc = _clock(),
                            ErrorMessage = null
                        };
                        dirty = true;
                        restoredCount++;
                        restoredIds.Add(record.TransactionId);
                    }
                    else
                    {
                        string msg = string.IsNullOrWhiteSpace(stepResult.Error)
                            ? "Rollback handler returned failure."
                            : stepResult.Error;
                        firstError ??= msg;
                        _records[idx] = record with
                        {
                            Status = TransactionRecordStatus.RestoreFailed,
                            ErrorMessage = msg
                        };
                        dirty = true;
                        failedCount++;
                        failedIds.Add(record.TransactionId);
                    }
                }
            }
            finally
            {
                if (dirty)
                    PersistLocked(_records);
            }

            RollbackOperationStatus status;
            if (isSingle)
            {
                if (restoredCount == 1) status = RollbackOperationStatus.Succeeded;
                else if (skippedAlreadyRestored == 1) status = RollbackOperationStatus.AlreadyRestored;
                else if (skippedNotReversible == 1) status = RollbackOperationStatus.NotReversible;
                else status = RollbackOperationStatus.Failed;
            }
            else
            {
                if (failedCount > 0 && restoredCount > 0)
                    status = RollbackOperationStatus.PartiallySucceeded;
                else if (failedCount > 0)
                    status = RollbackOperationStatus.Failed;
                else if (restoredCount > 0)
                    status = RollbackOperationStatus.Succeeded;
                else if (skippedAlreadyRestored > 0)
                    status = RollbackOperationStatus.AlreadyRestored;
                else if (skippedNotReversible > 0)
                    status = RollbackOperationStatus.NotReversible;
                else
                    status = RollbackOperationStatus.NothingToRollback;
            }

            return new RollbackExecutionResult(
                status,
                restoredCount,
                failedCount,
                skippedNotReversible,
                skippedAlreadyRestored,
                restoredIds,
                failedIds,
                firstError);
        }

        private List<int> GetReverseOrderIndicesLocked(Func<TransactionRecord, bool> predicate)
            => _records
                .Select((record, index) => (record, index))
                .Where(pair => predicate(pair.record))
                .OrderByDescending(pair => pair.record.TimestampUtc)
                .ThenByDescending(pair => pair.index)
                .Select(pair => pair.index)
                .ToList();

        private static IReadOnlyList<TransactionRecord> OrderReverseChronological(IReadOnlyList<TransactionRecord> records)
            => records
                .Select((record, index) => (record, index))
                .OrderByDescending(pair => pair.record.TimestampUtc)
                .ThenByDescending(pair => pair.index)
                .Select(pair => pair.record)
                .ToList();

        private void EnsureLoadedLocked()
        {
            if (_loaded)
                return;

            _loaded = true;
            LastLoadDiagnostics = new LedgerLoadDiagnostics(false);

            if (ElevatedIpcChannel.HasReparsePointInPath(_ledgerPath))
            {
                LastLoadDiagnostics = new LedgerLoadDiagnostics(false, null, "Ledger path contains a reparse point.");
                _records = new List<TransactionRecord>();
                return;
            }

            if (!File.Exists(_ledgerPath))
            {
                _records = new List<TransactionRecord>();
                return;
            }

            try
            {
                byte[] bytes = File.ReadAllBytes(_ledgerPath);
                if (bytes.Length == 0)
                    throw new InvalidDataException("Ledger file is empty.");

                if (!TryParseLedger(bytes, out var parsed, out string error) || parsed == null)
                    throw new InvalidDataException(error);

                _records = parsed;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException)
            {
                string? quarantined = TryQuarantineCorruptFileLocked();
                LastLoadDiagnostics = new LedgerLoadDiagnostics(true, quarantined, ex.Message);
                _records = new List<TransactionRecord>();
            }
        }

        private string? TryQuarantineCorruptFileLocked()
        {
            try
            {
                if (!File.Exists(_ledgerPath))
                    return null;

                string dir = Path.GetDirectoryName(_ledgerPath) ?? Path.GetTempPath();
                string baseName = Path.GetFileNameWithoutExtension(_ledgerPath);
                string stamp = _clock().UtcDateTime.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
                string quarantineName = $"{baseName}.corrupt-{stamp}-{Guid.NewGuid():N}.json";
                string quarantinePath = Path.Combine(dir, quarantineName);
                File.Move(_ledgerPath, quarantinePath, overwrite: true);
                return quarantinePath;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        private void PersistLocked(IReadOnlyList<TransactionRecord> records)
        {
            if (ElevatedIpcChannel.HasReparsePointInPath(_ledgerPath))
                throw new InvalidOperationException("Refusing to write ledger through a reparse point.");

            string? dir = Path.GetDirectoryName(_ledgerPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
                if (ElevatedIpcChannel.HasReparsePointInPath(_ledgerPath))
                    throw new InvalidOperationException("Created ledger directory resolved to a reparse point.");
            }

            byte[] payload = SerializeLedger(records);
            string tempPath = _ledgerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string backupPath = _ledgerPath + ".bak";

            try
            {
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(payload, 0, payload.Length);
                    fs.Flush(flushToDisk: true);
                }

                if (File.Exists(_ledgerPath))
                    File.Replace(tempPath, _ledgerPath, backupPath, ignoreMetadataErrors: true);
                else
                    File.Move(tempPath, _ledgerPath, overwrite: false);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        private static byte[] SerializeLedger(IReadOnlyList<TransactionRecord> records)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteNumber("schemaVersion", CurrentSchemaVersion);
                writer.WriteStartArray("records");
                foreach (var rec in records)
                {
                    writer.WriteStartObject();
                    writer.WriteString("transactionId", rec.TransactionId.ToString("N"));
                    writer.WriteString("batchGroupId", rec.BatchGroupId.ToString("N"));
                    writer.WriteString("timestampUtc", rec.TimestampUtc.UtcDateTime.ToString("O"));
                    writer.WriteString("category", rec.Category);
                    writer.WriteString("targetId", rec.TargetId);
                    writer.WriteString("actionId", rec.ActionId);
                    writer.WriteString("displayTitleKey", rec.DisplayTitleKey);

                    writer.WritePropertyName("beforeState");
                    BatchPlanContract.WriteStateValue(writer, rec.BeforeState);

                    writer.WritePropertyName("afterState");
                    if (rec.AfterState != null)
                        BatchPlanContract.WriteStateValue(writer, rec.AfterState);
                    else
                        writer.WriteNullValue();

                    writer.WriteBoolean("isReversible", rec.IsReversible);
                    writer.WriteString("status", rec.Status.ToString());

                    if (rec.RestoredAtUtc.HasValue)
                        writer.WriteString("restoredAtUtc", rec.RestoredAtUtc.Value.UtcDateTime.ToString("O"));
                    else
                        writer.WriteNull("restoredAtUtc");

                    if (rec.ErrorMessage != null)
                        writer.WriteString("errorMessage", rec.ErrorMessage);
                    else
                        writer.WriteNull("errorMessage");

                    if (rec.Metadata != null && rec.Metadata.Count > 0)
                    {
                        writer.WriteStartObject("metadata");
                        foreach (var kv in rec.Metadata)
                            writer.WriteString(kv.Key, kv.Value);
                        writer.WriteEndObject();
                    }
                    else
                    {
                        writer.WriteNull("metadata");
                    }

                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            return stream.ToArray();
        }

        private static bool TryParseLedger(
            byte[] bytes,
            out List<TransactionRecord>? records,
            out string error)
        {
            records = null;
            error = string.Empty;

            using var doc = JsonDocument.Parse(bytes, StrictJsonOptions);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Ledger root must be a JSON object.";
                return false;
            }

            if (!root.TryGetProperty("schemaVersion", out var versionEl)
                || versionEl.ValueKind != JsonValueKind.Number
                || !versionEl.TryGetInt32(out int version)
                || version != CurrentSchemaVersion)
            {
                error = "Unsupported ledger schemaVersion.";
                return false;
            }

            if (!root.TryGetProperty("records", out var recordsEl)
                || recordsEl.ValueKind != JsonValueKind.Array)
            {
                error = "Ledger 'records' array is missing.";
                return false;
            }

            var list = new List<TransactionRecord>();
            var seenIds = new HashSet<Guid>();

            foreach (var item in recordsEl.EnumerateArray())
            {
                if (!TryParseRecord(item, out var rec, out error) || rec == null)
                    return false;

                if (!seenIds.Add(rec.TransactionId))
                {
                    error = "Duplicate transactionId in ledger.";
                    return false;
                }

                list.Add(rec);
            }

            records = list;
            return true;
        }

        private static bool TryParseRecord(
            JsonElement item,
            out TransactionRecord? record,
            out string error)
        {
            record = null;
            error = string.Empty;
            if (item.ValueKind != JsonValueKind.Object)
            {
                error = "Record must be a JSON object.";
                return false;
            }

            if (!TryReadGuid(item, "transactionId", out Guid txId, out error)
                || !TryReadGuid(item, "batchGroupId", out Guid groupId, out error)
                || !TryReadDate(item, "timestampUtc", out var timestampUtc, out error)
                || !TryReadRequiredString(item, "category", out string category, out error)
                || !TryReadRequiredString(item, "targetId", out string targetId, out error)
                || !TryReadRequiredString(item, "actionId", out string actionId, out error)
                || !TryReadRequiredString(item, "displayTitleKey", out string titleKey, out error))
            {
                return false;
            }

            if (!item.TryGetProperty("beforeState", out var beforeEl)
                || !BatchPlanContract.TryReadState(beforeEl, out var beforeState, out error)
                || beforeState == null)
            {
                if (error.Length == 0) error = "Missing or invalid beforeState.";
                return false;
            }

            if (!item.TryGetProperty("afterState", out var afterEl)
                || !BatchPlanContract.TryReadNullableState(afterEl, out var afterState, out error))
            {
                if (error.Length == 0) error = "Invalid afterState.";
                return false;
            }

            if (!item.TryGetProperty("isReversible", out var revEl)
                || (revEl.ValueKind != JsonValueKind.True && revEl.ValueKind != JsonValueKind.False))
            {
                error = "Invalid isReversible flag.";
                return false;
            }

            if (!TryReadRequiredString(item, "status", out string statusStr, out error)
                || !Enum.TryParse<TransactionRecordStatus>(statusStr, ignoreCase: false, out var status)
                || Enum.GetName(status) != statusStr)
            {
                error = "Invalid transaction status.";
                return false;
            }

            DateTimeOffset? restoredAtUtc = null;
            if (item.TryGetProperty("restoredAtUtc", out var restoredEl)
                && restoredEl.ValueKind != JsonValueKind.Null)
            {
                if (!TryReadDate(item, "restoredAtUtc", out var parsedRestored, out error))
                    return false;
                restoredAtUtc = parsedRestored;
            }

            string? errorMessage = null;
            if (item.TryGetProperty("errorMessage", out var errEl)
                && errEl.ValueKind != JsonValueKind.Null)
            {
                if (errEl.ValueKind != JsonValueKind.String)
                {
                    error = "Invalid errorMessage field.";
                    return false;
                }
                errorMessage = errEl.GetString();
            }

            IReadOnlyDictionary<string, string>? metadata = null;
            if (item.TryGetProperty("metadata", out var metaEl)
                && metaEl.ValueKind != JsonValueKind.Null)
            {
                if (metaEl.ValueKind != JsonValueKind.Object)
                {
                    error = "Invalid metadata field.";
                    return false;
                }
                var dict = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var prop in metaEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        error = "Metadata values must be strings.";
                        return false;
                    }
                    dict[prop.Name] = prop.Value.GetString() ?? string.Empty;
                }
                metadata = dict;
            }

            record = new TransactionRecord(
                txId,
                groupId,
                timestampUtc,
                category,
                targetId,
                actionId,
                titleKey,
                beforeState,
                afterState,
                revEl.GetBoolean(),
                status,
                restoredAtUtc,
                errorMessage,
                metadata);
            return true;
        }

        private static bool TryReadGuid(JsonElement obj, string name, out Guid value, out string error)
        {
            value = Guid.Empty;
            if (!TryReadRequiredString(obj, name, out string raw, out error))
                return false;
            if (!Guid.TryParse(raw, out value) || value == Guid.Empty)
            {
                error = $"Invalid GUID field '{name}'.";
                return false;
            }
            return true;
        }

        private static bool TryReadDate(JsonElement obj, string name, out DateTimeOffset value, out string error)
        {
            value = default;
            if (!TryReadRequiredString(obj, name, out string raw, out error))
                return false;
            if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out value))
            {
                error = $"Invalid timestamp field '{name}'.";
                return false;
            }
            return true;
        }

        private static bool TryReadRequiredString(JsonElement obj, string name, out string value, out string error)
        {
            value = string.Empty;
            error = string.Empty;
            if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String)
            {
                error = $"Missing or invalid string field '{name}'.";
                return false;
            }
            value = el.GetString() ?? string.Empty;
            if (value.Length == 0)
            {
                error = $"Field '{name}' cannot be empty.";
                return false;
            }
            return true;
        }

        private static void ValidateNewRecord(TransactionRecord record)
        {
            if (record == null) throw new ArgumentNullException(nameof(record));
            if (record.TransactionId == Guid.Empty)
                throw new ArgumentException("TransactionId cannot be empty.", nameof(record));
            if (record.BatchGroupId == Guid.Empty)
                throw new ArgumentException("BatchGroupId cannot be empty.", nameof(record));
            if (string.IsNullOrWhiteSpace(record.Category))
                throw new ArgumentException("Category cannot be empty.", nameof(record));
            if (string.IsNullOrWhiteSpace(record.TargetId))
                throw new ArgumentException("TargetId cannot be empty.", nameof(record));
            if (string.IsNullOrWhiteSpace(record.ActionId))
                throw new ArgumentException("ActionId cannot be empty.", nameof(record));
            if (string.IsNullOrWhiteSpace(record.DisplayTitleKey))
                throw new ArgumentException("DisplayTitleKey cannot be empty.", nameof(record));
            if (record.BeforeState == null)
                throw new ArgumentException("BeforeState cannot be null.", nameof(record));
        }

        private static RollbackExecutionResult EmptyResult(RollbackOperationStatus status, string error)
            => new(status, 0, 0, 0, 0, Array.Empty<Guid>(), Array.Empty<Guid>(), error);

        public void Dispose() => _gate.Dispose();
    }
}
