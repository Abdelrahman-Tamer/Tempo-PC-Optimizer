using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Tempo.Services
{
    /// <summary>
    /// Single result channel between the elevated helper (same EXE, possibly
    /// running under a different administrator account than the interactive
    /// user) and the unelevated parent.
    ///
    /// The channel lives in %ProgramData%\Tempo instead of the elevated
    /// account's %AppData%, so the result is not lost when UAC is approved
    /// with a different admin account (P1 #14). Every existing path
    /// component is checked for a reparse point before reading or writing,
    /// so a junction/symlink planted in the path cannot redirect the
    /// elevated write outside the channel (P1 #6). The directory and file
    /// get a protected DACL owned by Administrators:
    /// Administrators/SYSTEM full control, Authenticated Users read
    /// only (no write, no delete-child — stale files are cleared by
    /// the elevated helper, never by the unelevated parent). Each run
    /// uses a random GUID correlation ID in the result filename, so a
    /// stale or planted result from another run is never read as this
    /// run's outcome.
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
        /// argument: only GUID "N" format (32 hex digits) is valid,
        /// so the value can never smuggle a path.</summary>
        public static bool TryParseCorrelationId(string? text, out Guid correlationId)
        {
            correlationId = Guid.Empty;
            return text != null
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
        /// True when any existing component of <paramref name="path"/>
        /// (including the final component) is a reparse point. Components
        /// that do not exist yet cannot redirect anything and are skipped;
        /// callers re-validate after creating the directory.
        /// </summary>
        public static bool HasReparsePointInPath(string path)
        {
            string full = Path.GetFullPath(path);
            string? root = Path.GetPathRoot(full);
            string current = root ?? string.Empty;
            string rest = root != null ? full.Substring(root.Length) : full;

            foreach (string part in rest.Split(
                         new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                current = current.Length == 0 ? part : Path.Combine(current, part);
                if (File.Exists(current) || Directory.Exists(current))
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Create the channel directory if needed, refusing a reparse point
        /// anywhere in its path, and (in production) restrict its DACL.
        /// Throws <see cref="InvalidOperationException"/> on a reparse point
        /// so the elevated helper fails honestly instead of writing through
        /// a planted junction.
        /// </summary>
        public static string EnsureChannelDirectory(string? rootOverride = null, bool applyAcl = true)
        {
            string dir = GetChannelDirectory(rootOverride);
            if (HasReparsePointInPath(dir))
                throw new InvalidOperationException(
                    "Refusing elevated IPC channel: reparse point in path " + dir);

            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            // Re-validate after creation: what now exists must still be a
            // plain directory, not something swapped in underneath us.
            if (HasReparsePointInPath(dir))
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
            // The elevated helper (admin) clears stale results from
            // earlier runs; the unelevated parent has read-only access
            // and cannot delete them itself.
            DeleteStaleResults(dir, keepCorrelationId: correlationId);
            string file = Path.Combine(dir,
                correlationId.HasValue
                    ? ResultFileNameFor(correlationId.Value)
                    : ResultFileName);
            if (HasReparsePointInPath(file))
                throw new InvalidOperationException(
                    "Refusing elevated IPC write: reparse point in path " + file);

            File.WriteAllText(file, json, Encoding.UTF8);

            if (applyAcl)
                RestrictFileAcl(file);
        }

        /// <summary>
        /// Read the elevated result. Returns false when the file is missing
        /// or any path component is a reparse point (a planted junction
        /// must not feed the parent a result from outside the channel).
        /// </summary>
        public static bool TryReadResult(out string? json, Guid? correlationId,
            string? rootOverride = null)
        {
            json = null;
            string file = correlationId.HasValue
                ? GetResultPath(correlationId.Value, rootOverride)
                : GetResultPath(rootOverride);
            if (HasReparsePointInPath(file))
                return false;
            if (!File.Exists(file))
                return false;
            json = File.ReadAllText(file, Encoding.UTF8);
            return true;
        }

        /// <summary>
        /// Clear a stale result before launching the helper. A reparse
        /// point as the file itself is unlinked (deleting a link never
        /// touches its target); a reparse point in a parent component
        /// means we do not touch anything through it.
        /// </summary>
        public static void DeleteStaleResult(string? rootOverride = null)
        {
            string dir = GetChannelDirectory(rootOverride);
            if (HasReparsePointInPath(dir))
                return;
            DeleteStaleResults(dir, keepCorrelationId: null);
        }

        /// <summary>
        /// Delete result files from earlier runs (legacy fixed name
        /// and GUID-named), keeping the current run's file. Only files
        /// matching the result naming pattern inside the channel
        /// directory are touched, and never through a reparse point.
        /// Best effort: with the tightened ACL only the elevated
        /// helper can delete, so an unelevated call simply leaves
        /// files for the helper to clear.
        /// </summary>
        public static void DeleteStaleResults(string channelDirectory,
            Guid? keepCorrelationId)
        {
            if (!Directory.Exists(channelDirectory)
                || HasReparsePointInPath(channelDirectory))
                return;
            string keepName = keepCorrelationId.HasValue
                ? ResultFileNameFor(keepCorrelationId.Value)
                : "";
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
                        // Deleting a link unlinks the link itself,
                        // never its target.
                        File.Delete(file);
                    }
                    catch (Exception ex) when (ex is IOException
                        or UnauthorizedAccessException)
                    {
                        // Best effort; see summary.
                    }
                }
            }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException)
            {
                // Best effort; see summary.
            }
        }

        private static void RestrictDirectoryAcl(string dir)
        {
            var info = new DirectoryInfo(dir);
            var security = info.GetAccessControl();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var authUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);

            security.ResetAccessRule(new FileSystemAccessRule(
                adminSid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                systemSid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            // Authenticated Users may only read results: no write, no
            // delete-child. Stale cleanup is the elevated helper's job.
            security.AddAccessRule(new FileSystemAccessRule(
                authUsersSid,
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(security);

            // Owner should be Administrators so a directory pre-created
            // by a standard user retains no owner-implicit rights. This
            // is best-effort after the DACL: if taking ownership is
            // refused, the protected DACL above still applies and the
            // result write must not fail over it.
            try
            {
                var ownerSecurity = info.GetAccessControl();
                ownerSecurity.SetOwner(adminSid);
                info.SetAccessControl(ownerSecurity);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException
                or System.Security.SecurityException or IOException)
            {
            }
        }

        private static void RestrictFileAcl(string file)
        {
            var info = new FileInfo(file);
            var security = info.GetAccessControl();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var authUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);

            security.ResetAccessRule(new FileSystemAccessRule(
                adminSid, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                systemSid, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                authUsersSid, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            info.SetAccessControl(security);

            try
            {
                var ownerSecurity = info.GetAccessControl();
                ownerSecurity.SetOwner(adminSid);
                info.SetAccessControl(ownerSecurity);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException
                or System.Security.SecurityException or IOException)
            {
            }
        }
    }

    /// <summary>
    /// Pure validation seam for the elevated helper (Slice 11:
    /// legacy commands retired; only the batch channel remains).
    /// Exact argument counts; the plan GUID + hash name the plan
    /// file, no path/action/parameter rides the command line.
    /// </summary>
    public static class ElevatedHelperValidation
    {
        public static bool HasValidArgumentCount(string[] args)
        {
            if (args == null || args.Length == 0)
                return false;
            string command = args[0];
            if (command.Equals("--run-batch", StringComparison.OrdinalIgnoreCase))
                return args.Length == 3
                    && ElevatedIpcChannel.TryParseCorrelationId(args[1], out _)
                    && IsSha256Hex(args[2]);
            if (command.Equals("--init-batch-channel", StringComparison.OrdinalIgnoreCase))
                return args.Length == 1;
            return false;
        }

        private static bool IsSha256Hex(string? text)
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
