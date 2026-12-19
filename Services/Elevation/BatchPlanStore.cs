using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Tempo.Services.Elevation
{
    /// <summary>
    /// Plan/result files for the batch helper under
    /// %ProgramData%\Tempo\batch. Filenames derive from the plan GUID
    /// only — no caller-supplied path is ever accepted. The interactive
    /// app writes the plan (CreateNew, flushed); the elevated helper
    /// verifies its SHA-256 against the launch argument before reading
    /// a single step, writes the result, and deletes the plan.
    ///
    /// Bootstrap (Gemini Phase B): no separate UAC in the normal flow.
    /// The interactive app creates the directory; the helper fixes the
    /// ACL after UAC consent and before executing. --init-batch-channel
    /// exists only as a rare fallback when directory creation is denied
    /// (e.g. %ProgramData%\Tempo already carries the read-only legacy
    /// ACL from ADR 0004).
    /// </summary>
    public static class BatchPlanStore
    {
        public const string BatchDirectoryName = "batch";

        public static string GetBatchDirectory(string? rootOverride = null)
            => Path.Combine(ElevatedIpcChannel.GetChannelDirectory(rootOverride),
                BatchDirectoryName);

        public static string PlanPath(Guid planId, string? rootOverride = null)
            => Path.Combine(GetBatchDirectory(rootOverride),
                $"plan-{planId:N}.json");

        public static string ResultPath(Guid planId, string? rootOverride = null)
            => Path.Combine(GetBatchDirectory(rootOverride),
                $"result-{planId:N}.json");

        /// <summary>Interactive side: create the batch directory if
        /// needed, refusing reparse points. Throws
        /// UnauthorizedAccessException when the legacy channel ACL blocks
        /// creation — the launcher then uses the init fallback once.</summary>
        public static string EnsureBatchDirectoryInteractive(
            string? rootOverride = null)
        {
            string dir = GetBatchDirectory(rootOverride);
            ThrowIfReparse(dir);
            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            ThrowIfReparse(dir);
            return dir;
        }

        /// <summary>Elevated side: create if needed and restrict the ACL
        /// before any plan is trusted. Authenticated Users may create a
        /// plan file and traverse to a known filename, but cannot list,
        /// delete others' files, or write results.</summary>
        public static string EnsureBatchDirectoryElevated(
            string? rootOverride = null, bool applyAcl = true)
        {
            string dir = EnsureBatchDirectoryInteractive(rootOverride);
            if (applyAcl)
                RestrictBatchDirectoryAcl(dir);
            return dir;
        }

        /// <summary>Write the plan with CreateNew so a pre-planted file
        /// can never be overwritten, flush to disk, and return the
        /// SHA-256 of the exact bytes written. The helper re-hashes the
        /// file it reads, so a torn or tampered write is rejected there
        /// rather than trusted here.</summary>
        public static string WritePlan(BatchPlan plan, string? rootOverride = null)
        {
            EnsureBatchDirectoryInteractive(rootOverride);
            string path = PlanPath(plan.PlanId, rootOverride);
            ThrowIfReparse(path);
            byte[] bytes = BatchPlanContract.SerializePlan(plan);
            if (bytes.Length > BatchPlanContract.MaxPlanBytes)
                throw new InvalidOperationException("Batch plan exceeds size cap.");
            using (var stream = new FileStream(path, FileMode.CreateNew,
                       FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            ThrowIfReparse(path);
            return BatchPlanContract.Sha256Hex(bytes);
        }

        public enum PlanReadOutcome
        {
            Ok,
            Missing,
            TooLarge,
            ReparseRefused
        }

        public static PlanReadOutcome TryReadPlanBytes(Guid planId,
            out byte[]? bytes, string? rootOverride = null)
        {
            bytes = null;
            string path = PlanPath(planId, rootOverride);
            if (ElevatedIpcChannel.HasReparsePointInPath(path))
                return PlanReadOutcome.ReparseRefused;
            FileStream stream;
            try
            {
                stream = new FileStream(path, FileMode.Open,
                    FileAccess.Read, FileShare.None);
            }
            catch (FileNotFoundException)
            {
                return PlanReadOutcome.Missing;
            }
            catch (DirectoryNotFoundException)
            {
                return PlanReadOutcome.Missing;
            }
            using (stream)
            {
                if (stream.Length > BatchPlanContract.MaxPlanBytes)
                    return PlanReadOutcome.TooLarge;
                bytes = new byte[stream.Length];
                int read = 0;
                while (read < bytes.Length)
                {
                    int chunk = stream.Read(bytes, read,
                        bytes.Length - read);
                    if (chunk == 0)
                        break;
                    read += chunk;
                }
                if (read != bytes.Length)
                    Array.Resize(ref bytes, read);
            }
            return PlanReadOutcome.Ok;
        }

        public static void DeletePlan(Guid planId, string? rootOverride = null)
            => DeleteFileBestEffort(PlanPath(planId, rootOverride));

        public static void WriteResult(BatchResult result,
            string? rootOverride = null, bool applyAcl = true)
        {
            EnsureBatchDirectoryElevated(rootOverride, applyAcl);
            string path = ResultPath(result.PlanId, rootOverride);
            ThrowIfReparse(path);
            // A stale or planted result for this GUID is removed by the
            // elevated helper, then created fresh; the interactive side
            // can never plant a result the helper would keep.
            if (File.Exists(path))
                File.Delete(path);
            byte[] bytes = BatchPlanContract.SerializeResult(result);
            using (var stream = new FileStream(path, FileMode.CreateNew,
                       FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            ThrowIfReparse(path);
            if (applyAcl)
                RestrictResultFileAcl(path);
        }

        public static bool TryReadResult(Guid planId, out BatchResult? result,
            string? rootOverride = null)
        {
            result = null;
            string path = ResultPath(planId, rootOverride);
            if (ElevatedIpcChannel.HasReparsePointInPath(path))
                return false;
            byte[] bytes;
            try
            {
                using var stream = new FileStream(path, FileMode.Open,
                    FileAccess.Read, FileShare.Read);
                if (stream.Length > BatchPlanContract.MaxPlanBytes)
                    return false;
                bytes = new byte[stream.Length];
                int read = 0;
                while (read < bytes.Length)
                {
                    int chunk = stream.Read(bytes, read,
                        bytes.Length - read);
                    if (chunk == 0)
                        break;
                    read += chunk;
                }
                if (read != bytes.Length)
                    Array.Resize(ref bytes, read);
            }
            catch (Exception ex) when (ex is FileNotFoundException
                or DirectoryNotFoundException or IOException
                or UnauthorizedAccessException)
            {
                return false;
            }
            return BatchPlanContract.TryParseResult(bytes, out result, out _)
                   && result != null && result.PlanId == planId;
        }

        /// <summary>All parseable result files currently in the channel,
        /// for orphan-result import after a crash.</summary>
        public static IReadOnlyList<BatchResult> ListResults(
            string? rootOverride = null)
        {
            var results = new List<BatchResult>();
            string dir = GetBatchDirectory(rootOverride);
            if (!Directory.Exists(dir)
                || ElevatedIpcChannel.HasReparsePointInPath(dir))
                return results;
            foreach (string file in Directory.GetFiles(dir, "result-*.json"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (!Guid.TryParseExact(name.Substring("result-".Length),
                        "N", out var planId))
                    continue;
                if (TryReadResult(planId, out var result, rootOverride)
                    && result != null)
                    results.Add(result);
            }
            return results;
        }

        public static void DeleteResult(Guid planId, string? rootOverride = null)
            => DeleteFileBestEffort(ResultPath(planId, rootOverride));

        /// <summary>Elevated cleanup of abandoned plan/result files older
        /// than one hour. Only GUID-named files in the batch directory
        /// are touched, never through a reparse point.</summary>
        public static void CleanupStaleFiles(DateTimeOffset nowUtc,
            string? rootOverride = null)
        {
            string dir = GetBatchDirectory(rootOverride);
            if (!Directory.Exists(dir)
                || ElevatedIpcChannel.HasReparsePointInPath(dir))
                return;
            foreach (string pattern in new[] { "plan-*.json", "result-*.json" })
            {
                foreach (string file in Directory.GetFiles(dir, pattern))
                {
                    string name = Path.GetFileNameWithoutExtension(file);
                    int dash = name.IndexOf('-');
                    if (dash < 0
                        || !Guid.TryParseExact(name.Substring(dash + 1),
                            "N", out _))
                        continue;
                    try
                    {
                        var written = new DateTimeOffset(
                            File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
                        if (nowUtc - written > TimeSpan.FromHours(1))
                            File.Delete(file);
                    }
                    catch (Exception ex) when (ex is IOException
                        or UnauthorizedAccessException)
                    {
                        // Best effort; the next batch retries.
                    }
                }
            }
        }

        private static void ThrowIfReparse(string path)
        {
            if (ElevatedIpcChannel.HasReparsePointInPath(path))
                throw new InvalidOperationException(
                    "Refusing batch channel: reparse point in path " + path);
        }

        private static void DeleteFileBestEffort(string path)
        {
            try
            {
                // Deleting a link unlinks the link, never its target; a
                // reparse parent component means touch nothing.
                string? parent = Path.GetDirectoryName(path);
                if (parent != null
                    && ElevatedIpcChannel.HasReparsePointInPath(parent))
                    return;
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException)
            {
                // Best effort: stale cleanup by the helper covers it.
            }
        }

        private static void RestrictBatchDirectoryAcl(string dir)
        {
            var info = new DirectoryInfo(dir);
            var security = info.GetAccessControl();
            security.SetAccessRuleProtection(isProtected: true,
                preserveInheritance: false);

            var adminSid = new SecurityIdentifier(
                WellKnownSidType.BuiltinAdministratorsSid, null);
            var systemSid = new SecurityIdentifier(
                WellKnownSidType.LocalSystemSid, null);
            var authUsersSid = new SecurityIdentifier(
                WellKnownSidType.AuthenticatedUserSid, null);

            security.ResetAccessRule(new FileSystemAccessRule(
                adminSid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                systemSid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            // Interactive users may create a plan file and traverse to a
            // known result filename. No list, no delete-child, no write
            // to existing files, and nothing inherits onto files — the
            // helper sets the result file ACL explicitly. Two-account
            // behavior of this ACL is a documented manual check; CI
            // cannot prove it (see ADR 0004).
            security.AddAccessRule(new FileSystemAccessRule(
                authUsersSid,
                FileSystemRights.CreateFiles | FileSystemRights.Traverse
                    | FileSystemRights.ReadAttributes,
                InheritanceFlags.None, PropagationFlags.None,
                AccessControlType.Allow));
            info.SetAccessControl(security);
            TrySetOwnerAdministrators(info, adminSid);
        }

        private static void RestrictResultFileAcl(string file)
        {
            var info = new FileInfo(file);
            var security = info.GetAccessControl();
            security.SetAccessRuleProtection(isProtected: true,
                preserveInheritance: false);

            var adminSid = new SecurityIdentifier(
                WellKnownSidType.BuiltinAdministratorsSid, null);
            var systemSid = new SecurityIdentifier(
                WellKnownSidType.LocalSystemSid, null);
            var authUsersSid = new SecurityIdentifier(
                WellKnownSidType.AuthenticatedUserSid, null);

            security.ResetAccessRule(new FileSystemAccessRule(
                adminSid, FileSystemRights.FullControl,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                systemSid, FileSystemRights.FullControl,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                authUsersSid, FileSystemRights.ReadAndExecute,
                AccessControlType.Allow));
            info.SetAccessControl(security);
            TrySetOwnerAdministrators(info, adminSid);
        }

        private static void TrySetOwnerAdministrators(FileSystemInfo info,
            SecurityIdentifier adminSid)
        {
            // Owner should be Administrators so a directory pre-created
            // by a standard user retains no owner-implicit rights.
            // Best-effort after the DACL, same as the legacy channel.
            try
            {
                if (info is DirectoryInfo directory)
                {
                    var security = directory.GetAccessControl();
                    security.SetOwner(adminSid);
                    directory.SetAccessControl(security);
                }
                else if (info is FileInfo file)
                {
                    var security = file.GetAccessControl();
                    security.SetOwner(adminSid);
                    file.SetAccessControl(security);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException
                or System.Security.SecurityException or IOException)
            {
            }
        }
    }
}
