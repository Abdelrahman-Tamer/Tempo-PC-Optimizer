using System;
using System.IO;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Tempo.Services.Elevation
{
    /// <summary>
    /// Plan/result files for the batch helper under %ProgramData%\Tempo\batch.
    /// Filenames derive strictly from the plan GUID; every path component is
    /// verified free of reparse points; plans are written with CreateNew and
    /// flushed to disk before hash computation.
    /// </summary>
    public static class BatchPlanStore
    {
        public const string BatchDirectoryName = "batch";

        public enum PlanReadOutcome
        {
            Ok,
            Missing,
            TooLarge,
            ReparseRefused
        }

        public static string GetBatchDirectory(string? rootOverride = null)
            => Path.Combine(ElevatedIpcChannel.GetChannelDirectory(rootOverride),
                BatchDirectoryName);

        public static string PlanPath(Guid planId, string? rootOverride = null)
            => Path.Combine(GetBatchDirectory(rootOverride), $"plan-{planId:N}.json");

        public static string ResultPath(Guid planId, string? rootOverride = null)
            => Path.Combine(GetBatchDirectory(rootOverride), $"result-{planId:N}.json");

        public static string EnsureBatchDirectoryInteractive(string? rootOverride = null)
        {
            string dir = GetBatchDirectory(rootOverride);
            ThrowIfReparse(dir);
            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            if (ElevatedIpcChannel.HasReparsePointInPath(dir, requireAllExist: true))
                throw new InvalidOperationException("Refusing batch channel: reparse point in path " + dir);
            return dir;
        }

        public static string EnsureBatchDirectoryElevated(string? rootOverride = null, bool applyAcl = true)
        {
            string dir = EnsureBatchDirectoryInteractive(rootOverride);
            if (applyAcl)
                RestrictBatchDirectoryAcl(dir);
            return dir;
        }

        public static string WritePlan(BatchPlan plan, string? rootOverride = null)
        {
            EnsureBatchDirectoryInteractive(rootOverride);
            string path = PlanPath(plan.PlanId, rootOverride);
            ThrowIfReparse(path);
            byte[] bytes = BatchPlanContract.SerializePlan(plan);
            if (bytes.Length > BatchPlanContract.MaxPlanBytes)
                throw new InvalidOperationException("Batch plan exceeds size cap.");
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            if (ElevatedIpcChannel.HasReparsePointInPath(path, requireAllExist: true))
                throw new InvalidOperationException("Refusing batch channel: reparse point in path " + path);
            return BatchPlanContract.Sha256Hex(bytes);
        }

        public static PlanReadOutcome TryReadPlanBytes(Guid planId, out byte[]? bytes, string? rootOverride = null)
        {
            bytes = null;
            string path = PlanPath(planId, rootOverride);
            if (ElevatedIpcChannel.HasReparsePointInPath(path, requireAllExist: false))
                return PlanReadOutcome.ReparseRefused;
            FileStream stream;
            try
            {
                stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return PlanReadOutcome.Missing;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                return PlanReadOutcome.ReparseRefused;
            }
            using (stream)
            {
                if (stream.Length > BatchPlanContract.MaxPlanBytes)
                    return PlanReadOutcome.TooLarge;
                bytes = new byte[stream.Length];
                int read = 0;
                while (read < bytes.Length)
                {
                    int chunk = stream.Read(bytes, read, bytes.Length - read);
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

        public static void WriteResult(BatchResult result, string? rootOverride = null, bool applyAcl = true)
        {
            EnsureBatchDirectoryElevated(rootOverride, applyAcl);
            string path = ResultPath(result.PlanId, rootOverride);
            ThrowIfReparse(path);
            if (File.Exists(path))
                File.Delete(path);
            byte[] bytes = BatchPlanContract.SerializeResult(result);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            if (ElevatedIpcChannel.HasReparsePointInPath(path, requireAllExist: true))
                throw new InvalidOperationException("Refusing batch channel: reparse point in path " + path);
            if (applyAcl)
                RestrictResultFileAcl(path);
        }

        public static bool TryReadResult(Guid planId, out BatchResult? result, string? rootOverride = null)
        {
            result = null;
            string path = ResultPath(planId, rootOverride);
            if (ElevatedIpcChannel.HasReparsePointInPath(path, requireAllExist: true))
                return false;
            byte[] bytes;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length > BatchPlanContract.MaxPlanBytes)
                    return false;
                bytes = new byte[stream.Length];
                int read = 0;
                while (read < bytes.Length)
                {
                    int chunk = stream.Read(bytes, read, bytes.Length - read);
                    if (chunk == 0)
                        break;
                    read += chunk;
                }
                if (read != bytes.Length)
                    Array.Resize(ref bytes, read);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException
                or IOException or UnauthorizedAccessException or SecurityException)
            {
                return false;
            }
            return BatchPlanContract.TryParseResult(bytes, out result, out _)
                   && result != null && result.PlanId == planId;
        }

        public static void DeleteResult(Guid planId, string? rootOverride = null)
            => DeleteFileBestEffort(ResultPath(planId, rootOverride));

        public static void CleanupStaleFiles(DateTimeOffset nowUtc, string? rootOverride = null)
        {
            string dir = GetBatchDirectory(rootOverride);
            if (!Directory.Exists(dir) || ElevatedIpcChannel.HasReparsePointInPath(dir, requireAllExist: true))
                return;
            foreach (string pattern in new[] { "plan-*.json", "result-*.json" })
            {
                foreach (string file in Directory.GetFiles(dir, pattern))
                {
                    string name = Path.GetFileNameWithoutExtension(file);
                    int dash = name.IndexOf('-');
                    if (dash < 0 || !ElevatedIpcChannel.TryParseCorrelationId(name.Substring(dash + 1), out _))
                        continue;
                    try
                    {
                        var written = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
                        if (nowUtc - written > TimeSpan.FromHours(1))
                            File.Delete(file);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
        }

        private static void ThrowIfReparse(string path)
        {
            if (ElevatedIpcChannel.HasReparsePointInPath(path))
                throw new InvalidOperationException("Refusing batch channel: reparse point in path " + path);
        }

        private static void DeleteFileBestEffort(string path)
        {
            try
            {
                string? parent = Path.GetDirectoryName(path);
                if (parent != null && ElevatedIpcChannel.HasReparsePointInPath(parent))
                    return;
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        private static void RestrictBatchDirectoryAcl(string dir)
        {
            var info = new DirectoryInfo(dir);
            // Fresh DACL so no pre-existing explicit ACE survives.
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var authUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);

            security.AddAccessRule(new FileSystemAccessRule(
                adminSid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                systemSid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                authUsersSid,
                FileSystemRights.CreateFiles | FileSystemRights.Traverse | FileSystemRights.ReadAttributes,
                InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(security);
            TrySetOwnerAdministrators(info, adminSid);
        }

        private static void RestrictResultFileAcl(string file)
        {
            var info = new FileInfo(file);
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var authUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);

            security.AddAccessRule(new FileSystemAccessRule(adminSid, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(authUsersSid, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            info.SetAccessControl(security);
            TrySetOwnerAdministrators(info, adminSid);
        }

        private static void TrySetOwnerAdministrators(FileSystemInfo info, SecurityIdentifier adminSid)
        {
            try
            {
                if (info is DirectoryInfo directory)
                {
                    var security = new DirectorySecurity();
                    security.SetOwner(adminSid);
                    directory.SetAccessControl(security);
                }
                else if (info is FileInfo file)
                {
                    var security = new FileSecurity();
                    security.SetOwner(adminSid);
                    file.SetAccessControl(security);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
            {
            }
        }
    }
}
