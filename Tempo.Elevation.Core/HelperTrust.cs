using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Tempo.Services.Elevation
{
    public enum HelperTrustFailureReason
    {
        None = 0,
        AppPathUnavailable,
        NotUnderProgramFiles,
        HelperMissing,
        ReparsePointDetected,
        UntrustedOwnership,
        WeakAclDetected,
        AclInspectionFailed,
        SignatureInvalidOrMissing,
        PublisherMismatch,
        MissingCodeSigningEku,
        VersionMismatch,
        VerificationError
    }

    public sealed record HelperTrustVerdict(
        bool Allowed,
        HelperTrustFailureReason FailureReason,
        string? Reason,
        string? HelperPath);

    internal sealed record AclRuleSnapshot(
        SecurityIdentifier Identity,
        FileSystemRights Rights,
        AccessControlType AccessControlType,
        PropagationFlags PropagationFlags);

    internal sealed record SecurityDescriptorSnapshot(
        SecurityIdentifier? Owner,
        IReadOnlyList<AclRuleSnapshot> Rules);

    internal interface IHelperTrustProbes
    {
        IReadOnlyList<string> GetProgramFilesRoots();
        bool FileExists(string path);
        bool DirectoryExists(string path);
        bool HasReparsePoint(string path);
        SecurityDescriptorSnapshot GetDirectorySecurity(string path);
        SecurityDescriptorSnapshot GetFileSecurity(string path);
        AuthenticodeInspection VerifyAuthenticode(string path);
        bool VersionsMatch(string appPath, string helperPath);
    }

    /// <summary>
    /// Strict fail-closed trust gate executed before any elevated helper launch.
    /// Verifies Program Files installation directory, Administrators/SYSTEM/TrustedInstaller
    /// ownership and non-writable ACLs, absence of reparse points across every path
    /// component, WinVerifyTrust Authenticode chain, Code Signing EKU, exact
    /// SignPath Foundation publisher, and matching version.
    /// </summary>
    public static class HelperTrust
    {
        public const string HelperFileName = "Tempo.ElevatedHelper.exe";
        public const string ExpectedPublisher = "SignPath Foundation";
        public const string CodeSigningEku = AuthenticodeVerifier.CodeSigningEkuOid;

        private static readonly SecurityIdentifier AdminSid =
            new(WellKnownSidType.BuiltinAdministratorsSid, null);
        private static readonly SecurityIdentifier SystemSid =
            new(WellKnownSidType.LocalSystemSid, null);
        private static readonly SecurityIdentifier TrustedInstallerSid =
            new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

        private const int GenericWrite = 0x40000000;
        private const int GenericAll = 0x10000000;
        private const int WriteOrControlMask = (int)(
            FileSystemRights.WriteData
            | FileSystemRights.AppendData
            | FileSystemRights.WriteExtendedAttributes
            | FileSystemRights.DeleteSubdirectoriesAndFiles
            | FileSystemRights.WriteAttributes
            | FileSystemRights.Delete
            | FileSystemRights.ChangePermissions
            | FileSystemRights.TakeOwnership)
            | GenericWrite
            | GenericAll;

        public static HelperTrustVerdict Verify(string? appExePath = null)
            => Verify(appExePath, SystemHelperTrustProbes.Instance);

        internal static HelperTrustVerdict Verify(string? appExePath, IHelperTrustProbes probes)
        {
            try
            {
                string? rawApp = ResolveAppPath(appExePath);
                if (string.IsNullOrWhiteSpace(rawApp)
                    || rawApp.IndexOf('\0') >= 0)
                {
                    return Reject(HelperTrustFailureReason.AppPathUnavailable,
                        "Application executable path is unavailable.");
                }

                if (rawApp.TrimStart().StartsWith(@"\\", StringComparison.Ordinal))
                {
                    return Reject(HelperTrustFailureReason.NotUnderProgramFiles,
                        "System actions require Tempo installed under Program Files; network paths are rejected.");
                }

                string fullAppPath = Path.GetFullPath(rawApp.Trim());
                string? dir = Path.GetDirectoryName(fullAppPath);
                if (string.IsNullOrWhiteSpace(dir))
                {
                    return Reject(HelperTrustFailureReason.AppPathUnavailable,
                        "Application directory is unavailable.");
                }

                var pfRoots = probes.GetProgramFilesRoots();
                string? matchedRoot = FindMatchingProgramFilesRoot(dir, pfRoots);
                if (matchedRoot == null)
                {
                    return Reject(HelperTrustFailureReason.NotUnderProgramFiles,
                        "System actions require Tempo installed under Program Files.");
                }

                string helperPath = Path.Combine(dir, HelperFileName);
                if (!probes.FileExists(helperPath))
                {
                    return Reject(HelperTrustFailureReason.HelperMissing,
                        "Elevated helper binary is missing; reinstall Tempo.");
                }

                if (probes.HasReparsePoint(helperPath)
                    || (probes.FileExists(fullAppPath) && probes.HasReparsePoint(fullAppPath)))
                {
                    return Reject(HelperTrustFailureReason.ReparsePointDetected,
                        "Elevated helper path contains a reparse point; refusing elevation.");
                }

                var aclFailure = VerifyDirectoryTreeAndFileSecurity(dir, matchedRoot, helperPath, probes);
                if (aclFailure.HasValue)
                {
                    string aclMessage = aclFailure.Value switch
                    {
                        HelperTrustFailureReason.UntrustedOwnership =>
                            "Elevated helper directory or binary is not owned by Administrators, SYSTEM, or TrustedInstaller.",
                        HelperTrustFailureReason.WeakAclDetected =>
                            "Elevated helper directory or binary allows non-admin write access.",
                        _ => "Unable to verify directory or binary ACLs."
                    };
                    return Reject(aclFailure.Value, aclMessage);
                }

                var auth = probes.VerifyAuthenticode(helperPath);
                if (!auth.SignatureValid)
                {
                    return Reject(HelperTrustFailureReason.SignatureInvalidOrMissing,
                        "Elevated helper has no valid Authenticode signature.");
                }

                if (!AuthenticodeVerifier.IsExactPublisherMatch(
                        auth.Publisher, auth.SubjectDistinguishedName, ExpectedPublisher))
                {
                    return Reject(HelperTrustFailureReason.PublisherMismatch,
                        "Elevated helper signer does not match SignPath Foundation.");
                }

                if (!auth.EnhancedKeyUsageOids.Contains(CodeSigningEku, StringComparer.Ordinal))
                {
                    return Reject(HelperTrustFailureReason.MissingCodeSigningEku,
                        "Elevated helper certificate lacks the Code Signing EKU.");
                }

                if (!probes.VersionsMatch(fullAppPath, helperPath))
                {
                    return Reject(HelperTrustFailureReason.VersionMismatch,
                        "Elevated helper version does not match Tempo.");
                }

                return new HelperTrustVerdict(true, HelperTrustFailureReason.None, null, helperPath);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return Reject(HelperTrustFailureReason.VerificationError,
                    "Elevated helper trust verification failed: " + ex.Message);
            }
        }

        internal static bool IsUnderProgramFiles(string dir, params string[] programFilesRoots)
            => FindMatchingProgramFilesRoot(dir, programFilesRoots) != null;

        internal static HelperTrustFailureReason? EvaluateSecurityDescriptor(
            SecurityIdentifier? owner,
            IReadOnlyCollection<AclRuleSnapshot> rules,
            bool isDirectory)
        {
            if (!IsTrustedAdminSid(owner))
                return HelperTrustFailureReason.UntrustedOwnership;

            if (rules == null || rules.Count == 0)
                return HelperTrustFailureReason.WeakAclDetected;

            bool hasTrustedAllowRule = false;
            foreach (var rule in rules)
            {
                if (rule.AccessControlType != AccessControlType.Allow)
                    continue;

                if (IsTrustedAdminSid(rule.Identity))
                {
                    hasTrustedAllowRule = true;
                    continue;
                }

                // Standard Program Files directories carry CREATOR OWNER with
                // InheritOnly propagation; it grants nothing on the directory itself.
                if (isDirectory
                    && rule.Identity.IsWellKnown(WellKnownSidType.CreatorOwnerSid)
                    && (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0)
                {
                    continue;
                }

                if (((int)rule.Rights & WriteOrControlMask) != 0)
                    return HelperTrustFailureReason.WeakAclDetected;
            }

            return hasTrustedAllowRule ? null : HelperTrustFailureReason.WeakAclDetected;
        }

        private static HelperTrustFailureReason? VerifyDirectoryTreeAndFileSecurity(
            string dir,
            string matchedRoot,
            string helperPath,
            IHelperTrustProbes probes)
        {
            try
            {
                string rootNormalized = NormalizeDir(matchedRoot);
                string? current = NormalizeDir(dir);
                while (!string.IsNullOrEmpty(current))
                {
                    if (!probes.DirectoryExists(current))
                        return HelperTrustFailureReason.AclInspectionFailed;

                    var dirSec = probes.GetDirectorySecurity(current);
                    var dirResult = EvaluateSecurityDescriptor(dirSec.Owner, dirSec.Rules, isDirectory: true);
                    if (dirResult.HasValue)
                        return dirResult.Value;

                    if (string.Equals(current, rootNormalized, StringComparison.OrdinalIgnoreCase))
                        break;

                    string? parent = Path.GetDirectoryName(current.TrimEnd(Path.DirectorySeparatorChar));
                    if (string.IsNullOrEmpty(parent))
                        return HelperTrustFailureReason.AclInspectionFailed;
                    current = NormalizeDir(parent);
                }

                var fileSec = probes.GetFileSecurity(helperPath);
                return EvaluateSecurityDescriptor(fileSec.Owner, fileSec.Rules, isDirectory: false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return HelperTrustFailureReason.AclInspectionFailed;
            }
        }

        private static string? FindMatchingProgramFilesRoot(string dir, IReadOnlyList<string> roots)
        {
            if (string.IsNullOrWhiteSpace(dir) || dir.TrimStart().StartsWith(@"\\", StringComparison.Ordinal))
                return null;

            string dirFull;
            try
            {
                dirFull = NormalizeDir(Path.GetFullPath(dir));
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or SecurityException or NotSupportedException)
            {
                return null;
            }

            foreach (string root in roots)
            {
                if (string.IsNullOrWhiteSpace(root))
                    continue;
                string rootFull = NormalizeDir(Path.GetFullPath(root));
                // Require an installed subdirectory strictly below Program Files, never the root itself.
                if (dirFull.Length > rootFull.Length
                    && dirFull.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                {
                    return root;
                }
            }
            return null;
        }

        private static string NormalizeDir(string path)
            => path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
               + Path.DirectorySeparatorChar;

        private static bool IsTrustedAdminSid(SecurityIdentifier? sid)
            => sid != null
               && (sid.Equals(AdminSid)
                   || sid.Equals(SystemSid)
                   || sid.Equals(TrustedInstallerSid));

        private static string? ResolveAppPath(string? appExePath)
        {
            if (!string.IsNullOrWhiteSpace(appExePath))
                return appExePath;
            if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
                return Environment.ProcessPath;
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Tempo.exe");
        }

        private static HelperTrustVerdict Reject(HelperTrustFailureReason reasonCode, string message)
            => new(false, reasonCode, message, null);

        private sealed class SystemHelperTrustProbes : IHelperTrustProbes
        {
            internal static readonly SystemHelperTrustProbes Instance = new();

            public IReadOnlyList<string> GetProgramFilesRoots()
            {
                var roots = new List<string>(2);
                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                if (!string.IsNullOrWhiteSpace(pf)) roots.Add(pf);
                string pfx86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                if (!string.IsNullOrWhiteSpace(pfx86)) roots.Add(pfx86);
                return roots;
            }

            public bool FileExists(string path) => File.Exists(path);
            public bool DirectoryExists(string path) => Directory.Exists(path);

            public bool HasReparsePoint(string path)
                => ElevatedIpcChannel.HasReparsePointInPath(path, requireAllExist: true);

            public SecurityDescriptorSnapshot GetDirectorySecurity(string path)
                => SnapshotSecurity(new DirectoryInfo(path).GetAccessControl());

            public SecurityDescriptorSnapshot GetFileSecurity(string path)
                => SnapshotSecurity(new FileInfo(path).GetAccessControl());

            public AuthenticodeInspection VerifyAuthenticode(string path)
                => AuthenticodeVerifier.VerifyFile(path);

            public bool VersionsMatch(string appPath, string helperPath)
            {
                try
                {
                    if (!File.Exists(appPath) || !File.Exists(helperPath))
                        return false;
                    var a = FileVersionInfo.GetVersionInfo(appPath);
                    var h = FileVersionInfo.GetVersionInfo(helperPath);
                    bool hasRealVersion = a.FileMajorPart > 0 || a.FileMinorPart > 0
                        || a.FileBuildPart > 0 || a.FilePrivatePart > 0;
                    return hasRealVersion
                        && a.FileMajorPart == h.FileMajorPart
                        && a.FileMinorPart == h.FileMinorPart
                        && a.FileBuildPart == h.FileBuildPart
                        && a.FilePrivatePart == h.FilePrivatePart;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    return false;
                }
            }

            private static SecurityDescriptorSnapshot SnapshotSecurity(FileSystemSecurity security)
            {
                var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
                var list = new List<AclRuleSnapshot>();
                foreach (FileSystemAccessRule rule in security.GetAccessRules(
                    includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
                {
                    if (rule.IdentityReference is SecurityIdentifier sid)
                    {
                        list.Add(new AclRuleSnapshot(
                            sid, rule.FileSystemRights, rule.AccessControlType, rule.PropagationFlags));
                    }
                }
                return new SecurityDescriptorSnapshot(owner, list);
            }
        }
    }
}
