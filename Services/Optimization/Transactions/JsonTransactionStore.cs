using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tempo.Services.Optimization.Transactions
{
    /// <summary>
    /// Atomic per-transaction JSON store under
    /// %LocalAppData%\Tempo\transactions. The interactive user is both
    /// writer and reader, so the ledger never lives in the elevated IPC
    /// channel (a user-writable file an elevated helper later trusts would
    /// be a local privilege-escalation vector). Each file carries a
    /// SHA-256 content hash: tamper/corruption detection only, not
    /// security against the same user account (ADR 0008).
    /// </summary>
    internal sealed class JsonTransactionStore
    {
        internal const int CurrentSchemaVersion = 1;
        internal const int RetentionLimit = 50;

        private readonly string _directory;
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };

        internal JsonTransactionStore(string? rootOverride = null)
        {
            string root = rootOverride
                ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _directory = Path.Combine(root, "Tempo", "transactions");
        }

        internal string DirectoryPath => _directory;

        private string PathFor(Guid id) => Path.Combine(_directory, $"tx-{id:N}.json");

        internal void EnsureDirectory()
        {
            if (ElevatedIpcChannel.HasReparsePointInPath(_directory))
                throw new InvalidOperationException(
                    "Refusing transaction ledger: reparse point in path " + _directory);
            if (!Directory.Exists(_directory))
                Directory.CreateDirectory(_directory);
            if (ElevatedIpcChannel.HasReparsePointInPath(_directory))
                throw new InvalidOperationException(
                    "Refusing transaction ledger: reparse point in path " + _directory);
        }

        internal void Save(OptimizationTransaction tx)
        {
            EnsureDirectory();
            string target = PathFor(tx.TransactionId);
            if (ElevatedIpcChannel.HasReparsePointInPath(target))
                throw new InvalidOperationException(
                    "Refusing transaction ledger write: reparse point in path " + target);

            var dto = TransactionDto.From(tx);
            dto.ContentSha256 = ComputeHash(dto);
            string json = JsonSerializer.Serialize(dto, JsonOptions);

            string tmp = Path.Combine(_directory, $"tx-{tx.TransactionId:N}.json.tmp-{Guid.NewGuid():N}");
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            try
            {
                if (File.Exists(target))
                    File.Replace(tmp, target, target + ".bak");
                else
                    File.Move(tmp, target);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
        }

        internal OptimizationTransaction? Load(Guid id)
        {
            string path = PathFor(id);
            if (ElevatedIpcChannel.HasReparsePointInPath(path))
                throw new InvalidOperationException(
                    "Refusing transaction ledger read: reparse point in path " + path);
            if (!File.Exists(path))
                return null;
            return TryLoadFile(path, quarantineOnFailure: true, out _);
        }

        internal IReadOnlyList<OptimizationTransaction> LoadAll()
        {
            EnsureDirectory();
            var result = new List<OptimizationTransaction>();
            foreach (string file in Directory.GetFiles(_directory, "tx-*.json"))
            {
                var tx = TryLoadFile(file, quarantineOnFailure: true,
                    out var lastWriteUtc);
                if (tx != null)
                    result.Add(tx);
                else
                    result.Add(CorruptPlaceholder(file, lastWriteUtc));
            }
            return result.OrderByDescending(t => t.CreatedUtc).ToList();
        }

        internal void PruneRetention()
        {
            var all = LoadAll().OrderBy(t => t.CreatedUtc).ToList();
            int excess = all.Count - RetentionLimit;
            if (excess <= 0)
                return;
            // Only closed transactions are pruned, RolledBack first, then
            // oldest Committed. Pending/PartiallyApplied/RollbackFailed/
            // Interrupted/Corrupt are never deleted automatically.
            // Cancelled records prune normally (nothing was applied).
            var candidates = all.Where(t => t.Status == TransactionStatus.RolledBack)
                .Concat(all.Where(t => t.Status == TransactionStatus.Cancelled))
                .Concat(all.Where(t => t.Status == TransactionStatus.Committed))
                .ToList();
            foreach (var tx in candidates.Take(excess))
            {
                string path = PathFor(tx.TransactionId);
                try
                {
                    if (File.Exists(path)) File.Delete(path);
                    if (File.Exists(path + ".bak")) File.Delete(path + ".bak");
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private OptimizationTransaction? TryLoadFile(string path,
            bool quarantineOnFailure, out DateTimeOffset lastWriteUtc)
        {
            lastWriteUtc = DateTimeOffset.MinValue;
            if (ElevatedIpcChannel.HasReparsePointInPath(path))
                throw new InvalidOperationException(
                    "Refusing transaction ledger read: reparse point in path " + path);
            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                var dto = JsonSerializer.Deserialize<TransactionDto>(json, JsonOptions);
                if (dto == null || dto.SchemaVersion != CurrentSchemaVersion)
                    throw new InvalidDataException("Unsupported transaction schema.");
                string expected = dto.ContentSha256 ?? string.Empty;
                dto.ContentSha256 = null;
                string actual = ComputeHash(dto);
                if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Transaction content hash mismatch.");
                return dto.ToTransaction();
            }
            catch (Exception ex) when (ex is JsonException
                                       or InvalidDataException
                                       or FormatException)
            {
                // Corruption only. IOException/UnauthorizedAccess are
                // transient (locked file, AV scan, ACL hiccup): they
                // propagate instead of quarantining a healthy ledger
                // file out from under its owner.
                // Capture the timestamp before the quarantine move:
                // afterwards the original path no longer exists.
                try
                {
                    lastWriteUtc = new DateTimeOffset(
                        File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
                }
                catch (Exception stampEx) when (stampEx is IOException
                    or UnauthorizedAccessException)
                {
                }
                if (quarantineOnFailure)
                    Quarantine(path);
                return null;
            }
        }

        private static void Quarantine(string path)
        {
            try
            {
                string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss");
                File.Move(path, path + ".corrupt-" + stamp, overwrite: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static OptimizationTransaction CorruptPlaceholder(
            string file, DateTimeOffset created)
        {
            Guid id = Guid.Empty;
            string name = Path.GetFileNameWithoutExtension(file);
            if (name.StartsWith("tx-", StringComparison.Ordinal))
                Guid.TryParseExact(name.Substring(3), "N", out id);
            return new OptimizationTransaction(
                id, Guid.Empty, created, null, "TxTitleCorrupt", null, "unknown",
                TransactionStatus.Corrupt, "unknown",
                new RestorePointOutcome(RestorePointStatus.NotRequested),
                Array.Empty<StateChangeEntry>());
        }

        private static string ComputeHash(TransactionDto dto)
        {
            string? saved = dto.ContentSha256;
            dto.ContentSha256 = null;
            string canonical = JsonSerializer.Serialize(dto, JsonOptions);
            dto.ContentSha256 = saved;
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private sealed class TransactionDto
        {
            public int SchemaVersion { get; set; }
            public Guid TransactionId { get; set; }
            public Guid SessionId { get; set; }
            public DateTimeOffset CreatedUtc { get; set; }
            public DateTimeOffset? CommittedUtc { get; set; }
            public string TitleKey { get; set; } = string.Empty;
            public Dictionary<string, string>? TitleArgs { get; set; }
            public string SourceSlice { get; set; } = string.Empty;
            public TransactionStatus Status { get; set; }
            public string AppVersion { get; set; } = string.Empty;
            public RestorePointDto RestorePoint { get; set; } = new RestorePointDto();
            public List<EntryDto> Entries { get; set; } = new List<EntryDto>();
            public string? ContentSha256 { get; set; }

            internal static TransactionDto From(OptimizationTransaction tx) => new TransactionDto
            {
                SchemaVersion = CurrentSchemaVersion,
                TransactionId = tx.TransactionId,
                SessionId = tx.SessionId,
                CreatedUtc = tx.CreatedUtc,
                CommittedUtc = tx.CommittedUtc,
                TitleKey = tx.TitleKey,
                TitleArgs = tx.TitleArgs == null
                    ? null
                    : new Dictionary<string, string>(tx.TitleArgs),
                SourceSlice = tx.SourceSlice,
                Status = tx.Status,
                AppVersion = tx.AppVersion,
                RestorePoint = new RestorePointDto
                {
                    Status = tx.RestorePoint.Status,
                    SequenceNumber = tx.RestorePoint.SequenceNumber,
                    Warning = tx.RestorePoint.Warning
                },
                Entries = tx.Entries.Select(EntryDto.From).ToList()
            };

            internal OptimizationTransaction ToTransaction() => new OptimizationTransaction(
                TransactionId, SessionId, CreatedUtc, CommittedUtc, TitleKey,
                TitleArgs, SourceSlice, Status, AppVersion,
                new RestorePointOutcome(RestorePoint.Status, RestorePoint.SequenceNumber,
                    RestorePoint.Warning),
                Entries.Select(e => e.ToEntry()).ToList());
        }

        private sealed class RestorePointDto
        {
            public RestorePointStatus Status { get; set; }
            public long? SequenceNumber { get; set; }
            public string? Warning { get; set; }
        }

        private sealed class EntryDto
        {
            public string ActionId { get; set; } = string.Empty;
            public string TargetId { get; set; } = string.Empty;
            public StateValueDto BeforeState { get; set; } = new StateValueDto();
            public StateValueDto? AfterState { get; set; }
            public bool IsReversible { get; set; }
            public DateTimeOffset RecordedUtc { get; set; }
            public EntryStepStatus StepStatus { get; set; }
            public string? Error { get; set; }
            public EntryRollbackStatus? RollbackStatus { get; set; }
            public DateTimeOffset? RolledBackUtc { get; set; }

            internal static EntryDto From(StateChangeEntry e) => new EntryDto
            {
                ActionId = e.ActionId,
                TargetId = e.TargetId,
                BeforeState = StateValueDto.From(e.BeforeState),
                AfterState = e.AfterState == null ? null : StateValueDto.From(e.AfterState),
                IsReversible = e.IsReversible,
                RecordedUtc = e.RecordedUtc,
                StepStatus = e.StepStatus,
                Error = e.Error,
                RollbackStatus = e.RollbackStatus,
                RolledBackUtc = e.RolledBackUtc
            };

            internal StateChangeEntry ToEntry() => new StateChangeEntry(
                ActionId, TargetId, BeforeState.ToValue(), AfterState?.ToValue(),
                IsReversible, RecordedUtc, StepStatus, Error, RollbackStatus, RolledBackUtc);
        }

        private sealed class StateValueDto
        {
            public string Kind { get; set; } = "missing";
            public string? Text { get; set; }
            public uint? DWord { get; set; }
            public string? Base64 { get; set; }
            public List<string>? Values { get; set; }

            internal static StateValueDto From(StateValue value) => value switch
            {
                StateValue.Missing => new StateValueDto { Kind = "missing" },
                StateValue.Text t => new StateValueDto { Kind = "text", Text = t.Value },
                StateValue.DWord d => new StateValueDto { Kind = "dword", DWord = d.Value },
                StateValue.Binary b => new StateValueDto { Kind = "binary", Base64 = b.Base64 },
                StateValue.MultiText m => new StateValueDto
                {
                    Kind = "multiText",
                    Values = m.Values.ToList()
                },
                _ => throw new InvalidOperationException("Unknown StateValue kind.")
            };

            internal StateValue ToValue() => Kind switch
            {
                "missing" => new StateValue.Missing(),
                "text" => new StateValue.Text(Text ?? string.Empty),
                "dword" => new StateValue.DWord(DWord ?? 0),
                "binary" => new StateValue.Binary(Base64 ?? string.Empty),
                "multiText" => new StateValue.MultiText(
                    Values ?? new List<string>()),
                _ => throw new InvalidDataException("Unknown state value kind: " + Kind)
            };
        }
    }
}
