using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Tempo.Services
{
    /// <summary>
    /// Shared result channel between elevated processes and the unelevated
    /// parent under %ProgramData%\Tempo.
    ///
    /// Every existing path component is checked for a reparse point before
    /// reading or writing (including dangling junctions/symlinks), and the
    /// directory/files carry a protected DACL owned by Administrators:
    /// Administrators/SYSTEM full control, Authenticated Users read only.
    /// Each run uses a random GUID "N" correlation ID.
    /// </summary>
    public static class ElevatedIpcChannel
    {
        public const string ResultFileName = "system-clean-result.json";
        public const string ChannelDirectoryName = "Tempo";

        /// <summary>Result filename for one run, derived from its
        /// random correlation ID (GUID "N" format).</summary>
        public static string ResultFileNameFor(Guid correlationId)
            => $"system-clean-result-{correlationId:N}.json";

        /// <summary>Strict correlation-ID parsing for the helper
        /// argument: only GUID "N" format (32 lowercase/uppercase hex digits)
        /// is valid, so the value can never smuggle a path.</summary>
        public static bool TryParseCorrelationId(string? text, out Guid correlationId)
        {
            correlationId = Guid.Empty;
            return text != null
                && text.Length == 32
                && Guid.TryParseExact(text, "N", out correlationId)
                && correlationId != Guid.Empty;
        }

        public static string GetChannelDirectory(string? rootOverride = null)
        {
            string root = rootOverride
                ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            return Path.Combine(root, ChannelDirectoryName);
        }

        public static string GetResultPath(string? rootOverride = null)
            => Path.Combine(GetChannelDirectory(rootOverride), ResultFileName);

        public static string GetResultPath(Guid correlationId, string? rootOverride = null)
            => Path.Combine(GetChannelDirectory(rootOverride),
                ResultFileNameFor(correlationId));

        /// <summary>
        /// True when any component of <paramref name="path"/> (including
        /// dangling reparse points) is a reparse point or cannot be safely
        /// inspected (fail closed). When <paramref name="requireAllExist"/>
        /// is true, missing components also return true.
        /// </summary>
        public static bool HasReparsePointInPath(string path)
            => HasReparsePointInPath(path, requireAllExist: false);

        public static bool HasReparsePointInPath(string path, bool requireAllExist)
        {
            if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0)
                return true;

            string trimmed = path.Trim();
            if (trimmed.StartsWith(@"\\", StringComparison.Ordinal)
                || trimmed.StartsWith("//", StringComparison.Ordinal))
                return true;

            string full;
            try
            {
                full = Path.GetFullPath(trimmed);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                or PathTooLongException or SecurityException)
            {
                return true;
            }

            string? root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && IsReparseOrUnreadable(root, requireAllExist))
                return true;

            string current = root ?? string.Empty;
            string rest = root != null ? full.Substring(root.Length) : full;

            foreach (string part in rest.Split(
                         new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                current = current.Length == 0 ? part : Path.Combine(current, part);
                if (IsReparseOrUnreadable(current, requireAllExist))
                    return true;
            }
            return false;
        }

        private static bool IsReparseOrUnreadable(string target, bool requireExists)
        {
            try
            {
                // Call File.GetAttributes directly so dangling junctions and
                // symlinks (where Directory.Exists/File.Exists return false)
                // are still inspected and rejected.
                FileAttributes attrs = File.GetAttributes(target);
                return (attrs & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return requireExists;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException
                or SecurityException or ArgumentException or NotSupportedException)
            {
                return true;
            }
        }

        /// <summary>
        /// Create the channel directory if needed, refusing a reparse point
        /// anywhere in its path, and (in production) restrict its DACL.
        /// </summary>
        public static string EnsureChannelDirectory(string? rootOverride = null, bool applyAcl = true)
        {
            string dir = GetChannelDirectory(rootOverride);
            if (HasReparsePointInPath(dir))
                throw new InvalidOperationException(
                    "Refusing elevated IPC channel: reparse point in path " + dir);

            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            if (HasReparsePointInPath(dir, requireAllExist: true))
                throw new InvalidOperationException(
                    "Refusing elevated IPC channel: reparse point in path " + dir);

            if (applyAcl)
                RestrictDirectoryAcl(dir);
            return dir;
        }

        /// <summary>Write the elevated result, refusing any reparse point.</summary>
        public static void WriteResult(string json, Guid? correlationId,
            string? rootOverride = null, bool applyAcl = true)
        {
            string dir = EnsureChannelDirectory(rootOverride, applyAcl);
            DeleteStaleResults(dir, keepCorrelationId: correlationId);
            string file = Path.Combine(dir,
                correlationId.HasValue
                    ? ResultFileNameFor(correlationId.Value)
                    : ResultFileName);
            if (HasReparsePointInPath(file))
                throw new InvalidOperationException(
                    "Refusing elevated IPC write: reparse point in path " + file);

            if (File.Exists(file))
                File.Delete(file);

            byte[] bytes = Encoding.UTF8.GetBytes(json);
            using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            if (HasReparsePointInPath(file, requireAllExist: true))
                throw new InvalidOperationException(
                    "Refusing elevated IPC write: reparse point detected after write " + file);

            if (applyAcl)
                RestrictFileAcl(file);
        }

        /// <summary>
        /// Read the elevated result. Returns false when the file is missing
        /// or any path component is a reparse point.
        /// </summary>
        public static bool TryReadResult(out string? json, Guid? correlationId,
            string? rootOverride = null)
        {
            json = null;
            string file = correlationId.HasValue
                ? GetResultPath(correlationId.Value, rootOverride)
                : GetResultPath(rootOverride);
            if (HasReparsePointInPath(file, requireAllExist: true))
                return false;
            try
            {
                json = File.ReadAllText(file, Encoding.UTF8);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                json = null;
                return false;
            }
        }

        /// <summary>Clear stale results before launching the helper.</summary>
        public static void DeleteStaleResult(string? rootOverride = null)
        {
            string dir = GetChannelDirectory(rootOverride);
            if (HasReparsePointInPath(dir))
                return;
            DeleteStaleResults(dir, keepCorrelationId: null);
        }

        /// <summary>Delete result files from earlier runs, keeping the current run's file.</summary>
        public static void DeleteStaleResults(string channelDirectory,
            Guid? keepCorrelationId)
        {
            if (!Directory.Exists(channelDirectory)
                || HasReparsePointInPath(channelDirectory, requireAllExist: true))
                return;
            string keepName = keepCorrelationId.HasValue
                ? ResultFileNameFor(keepCorrelationId.Value)
                : string.Empty;
            try
            {
                foreach (string file in Directory.GetFiles(
                    channelDirectory, "system-clean-result*.json"))
                {
                    string name = Path.GetFileName(file);
                    bool isResultFile = name.Equals(ResultFileName,
                            StringComparison.OrdinalIgnoreCase)
                        || (name.StartsWith("system-clean-result-",
                                StringComparison.OrdinalIgnoreCase)
                            && TryParseCorrelationId(
                                name.Substring("system-clean-result-".Length,
                                    name.Length - "system-clean-result-".Length
                                        - ".json".Length),
                                out _));
                    if (!isResultFile
                        || name.Equals(keepName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    try
                    {
                        File.Delete(file);
                    }
                    catch (Exception ex) when (ex is IOException
                        or UnauthorizedAccessException)
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException)
            {
            }
        }

        private static void RestrictDirectoryAcl(string dir)
        {
            var info = new DirectoryInfo(dir);
            // Build a fresh DACL instead of mutating GetAccessControl() so no
            // explicit attacker ACE on a pre-created folder can ever survive.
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
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(security);

            try
            {
                var ownerSecurity = new DirectorySecurity();
                ownerSecurity.SetOwner(adminSid);
                info.SetAccessControl(ownerSecurity);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException
                or SecurityException or IOException)
            {
            }
        }

        private static void RestrictFileAcl(string file)
        {
            var info = new FileInfo(file);
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var authUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);

            security.AddAccessRule(new FileSystemAccessRule(
                adminSid, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                systemSid, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                authUsersSid, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            info.SetAccessControl(security);

            try
            {
                var ownerSecurity = new FileSecurity();
                ownerSecurity.SetOwner(adminSid);
                info.SetAccessControl(ownerSecurity);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException
                or SecurityException or IOException)
            {
            }
        }
    }

    /// <summary>
    /// Legacy 2.2.8 validation seam for Tempo.exe self-elevation paths while
    /// migration to Tempo.ElevatedHelper completes. Legacy --trim is retired
    /// and unconditionally rejected here.
    /// </summary>
    public static class ElevatedHelperValidation
    {
        public const string ApprovedRunSubKey =
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        public const string ApprovedRun32SubKey =
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32";
        public const string RunSubKey =
            @"Software\Microsoft\Windows\CurrentVersion\Run";

        /// <summary>Strict argument count per command; legacy --trim is retired.</summary>
        public static bool HasValidArgumentCount(string[] args)
        {
            if (args == null || args.Length == 0)
                return false;

            string command = args[0];
            if (command.Equals("--set-approved", StringComparison.OrdinalIgnoreCase))
                return args.Length == 4;
            if (command.Equals("--measure-boot", StringComparison.OrdinalIgnoreCase))
                return args.Length == 1;
            if (command.Equals("--clean-system-temp", StringComparison.OrdinalIgnoreCase))
            {
                if (!ElevatedIpcChannel.TryParseCorrelationId(args.Length > 1 ? args[1] : null, out _))
                    return false;
                if (args.Length == 2)
                    return true;
                return args.Length == 3
                    && args[2].Equals("include-sensitive", StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        public static bool IsValidSetApprovedRequest(
            string? subPath,
            string? appName,
            byte[]? bytes,
            Func<string, bool> nameExistsInCorrespondingRunKey)
        {
            if (string.IsNullOrWhiteSpace(appName) || appName.Any(char.IsControl))
                return false;
            if (bytes == null || bytes.Length != 12)
                return false;
            if (bytes[0] != 0x02 && bytes[0] != 0x03)
                return false;
            if (!string.Equals(subPath, ApprovedRunSubKey, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(subPath, ApprovedRun32SubKey, StringComparison.OrdinalIgnoreCase))
                return false;
            return nameExistsInCorrespondingRunKey(appName);
        }
    }
}
