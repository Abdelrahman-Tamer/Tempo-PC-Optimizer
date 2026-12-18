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
    /// get a protected DACL: Administrators/SYSTEM full control, Users
    /// read (plus delete-child on the directory so the parent can clear a
    /// stale result).
    /// </summary>
    public static class ElevatedIpcChannel
    {
        public const string ResultFileName = "system-clean-result.json";
        public const string ChannelDirectoryName = "Tempo";

        public static string GetChannelDirectory(string? rootOverride = null)
        {
            string root = rootOverride
                ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            return Path.Combine(root, ChannelDirectoryName);
        }

        public static string GetResultPath(string? rootOverride = null)
            => Path.Combine(GetChannelDirectory(rootOverride), ResultFileName);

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
        public static void WriteResult(string json, string? rootOverride = null, bool applyAcl = true)
        {
            string dir = EnsureChannelDirectory(rootOverride, applyAcl);
            string file = Path.Combine(dir, ResultFileName);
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
        public static bool TryReadResult(out string? json, string? rootOverride = null)
        {
            json = null;
            string file = GetResultPath(rootOverride);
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
            string file = Path.Combine(dir, ResultFileName);
            try
            {
                if (File.Exists(file))
                    File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort: the helper overwrites the file, and a
                // leftover we cannot delete surfaces as a read/parse
                // failure rather than silent success.
            }
        }

        private static void RestrictDirectoryAcl(string dir)
        {
            var info = new DirectoryInfo(dir);
            var security = info.GetAccessControl();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

            security.ResetAccessRule(new FileSystemAccessRule(
                adminSid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                systemSid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            // Users may read results and delete a stale result file, but
            // may not create/replace files in the channel.
            security.AddAccessRule(new FileSystemAccessRule(
                usersSid,
                FileSystemRights.ReadAndExecute | FileSystemRights.DeleteSubdirectoriesAndFiles,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(security);
        }

        private static void RestrictFileAcl(string file)
        {
            var info = new FileInfo(file);
            var security = info.GetAccessControl();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

            security.ResetAccessRule(new FileSystemAccessRule(
                adminSid, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                systemSid, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                usersSid, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            info.SetAccessControl(security);
        }
    }

    /// <summary>
    /// Pure validation seam for the elevated helper commands (P1 #8). The
    /// helper is the same EXE relaunched with "runas", so every argument it
    /// accepts is attack surface for anything that can trigger a UAC prompt
    /// with crafted arguments: exact argument counts, an allowlist of
    /// StartupApproved subkeys (Run/Run32 only, no StartupFolder), only the
    /// enabled/disabled marker bytes 0x02/0x03, and the named app must
    /// already exist in the corresponding Run key. The 0x06 system-managed
    /// marker is therefore rejected as a value to write, and App.xaml.cs
    /// additionally refuses to overwrite an existing 0x06 entry.
    /// </summary>
    public static class ElevatedHelperValidation
    {
        public const string ApprovedRunSubKey =
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        public const string ApprovedRun32SubKey =
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32";
        public const string RunSubKey =
            @"Software\Microsoft\Windows\CurrentVersion\Run";

        /// <summary>Strict argument count per helper command; extra
        /// arguments are rejected, never ignored.</summary>
        public static bool HasValidArgumentCount(string[] args)
        {
            if (args == null || args.Length == 0)
                return false;

            string command = args[0];
            if (command.Equals("--set-approved", StringComparison.OrdinalIgnoreCase))
                return args.Length == 4;
            if (command.Equals("--measure-boot", StringComparison.OrdinalIgnoreCase))
                return args.Length == 1;
            if (command.Equals("--trim", StringComparison.OrdinalIgnoreCase))
                return args.Length == 2;
            if (command.Equals("--clean-system-temp", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Length == 2)
                    return true;
                return args.Length == 3
                    && args[2].Equals("include-sensitive", StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        /// <summary>
        /// Validate a decoded --set-approved request.
        /// <paramref name="nameExistsInCorrespondingRunKey"/> answers
        /// whether the app name already exists in the Run key matching the
        /// approved subkey (Run for Run, the 32-bit view Run for Run32);
        /// the helper may only toggle existing startup entries, never
        /// create approved entries for arbitrary names.
        /// </summary>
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
            // Only the enabled (0x02) and disabled (0x03) markers may be
            // written. This also rejects forging 0x06 system-managed.
            if (bytes[0] != 0x02 && bytes[0] != 0x03)
                return false;
            if (!string.Equals(subPath, ApprovedRunSubKey, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(subPath, ApprovedRun32SubKey, StringComparison.OrdinalIgnoreCase))
                return false;
            return nameExistsInCorrespondingRunKey(appName);
        }
    }
}
