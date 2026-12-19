using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;

namespace Tempo.Services.Elevation
{
    /// <summary>Slice 12 fail-closed gate before any UAC launch.
    /// The elevated image is the separate Tempo.ElevatedHelper.exe,
    /// trusted only from a Program Files install whose directory and
    /// file are not user-writable, with no reparse component. Signed
    /// builds (TEMPO_ENFORCE_SIGNING, set by the SignPath release
    /// pipeline) additionally require WinVerifyTrust, the exact
    /// SignPath Foundation publisher, the Code Signing EKU and a
    /// version matching Tempo.exe. Portable copies ship without the
    /// helper: admin actions are refused honestly, user-scope
    /// features keep working. Debug builds may use a sibling helper
    /// for local development only; Release never does.</summary>
    public static class HelperTrust
    {
        public const string HelperFileName = "Tempo.ElevatedHelper.exe";
        public const string ExpectedPublisher = "SignPath Foundation";
        public const string CodeSigningEku = "1.3.6.1.5.5.7.3.3";

#if TEMPO_ENFORCE_SIGNING
        public const bool EnforceSigning = true;
#else
        public const bool EnforceSigning = false;
#endif

        public sealed record Verdict(bool Allowed, string? Reason,
            string? HelperPath);

        public static Verdict Verify(string? appExePath = null)
        {
            string app = appExePath ?? Environment.ProcessPath
                ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                    "Tempo.exe");
            string? dir = Path.GetDirectoryName(Path.GetFullPath(app));
            if (dir == null)
                return new Verdict(false, "Install Tempo to use system actions.", null);
            string helper = Path.Combine(dir, HelperFileName);
#if DEBUG
            // Local development only: sibling helper from the build
            // output. Never compiled into Release.
            return File.Exists(helper)
                ? new Verdict(true, null, helper)
                : new Verdict(false, "Elevated helper is missing.", null);
#else
            if (!IsUnderProgramFiles(dir))
                return new Verdict(false,
                    "System actions require the installed Tempo in Program Files; the portable copy cannot elevate.", null);
            if (!File.Exists(helper))
                return new Verdict(false, "Elevated helper is missing; reinstall Tempo.", null);
            if (HasReparseComponent(helper))
                return new Verdict(false, "Elevated helper path is redirected; refusing to elevate.", null);
            if (IsUserWritable(dir) || IsUserWritable(helper))
                return new Verdict(false, "Elevated helper is user-writable; refusing to elevate.", null);
#if TEMPO_ENFORCE_SIGNING
            {
                var (valid, publisher) =
                    UpdateService.VerifyAuthenticode(helper);
                if (!valid || !string.Equals(publisher?.Trim(),
                        ExpectedPublisher, StringComparison.Ordinal))
                    return new Verdict(false,
                        "Elevated helper signature is not from SignPath Foundation; refusing to elevate.", null);
                if (!HasCodeSigningEku(helper))
                    return new Verdict(false,
                        "Elevated helper certificate lacks the Code Signing EKU; refusing to elevate.", null);
                if (!VersionsMatch(app, helper))
                    return new Verdict(false,
                        "Elevated helper version does not match Tempo; refusing to elevate.", null);
            }
#endif
            return new Verdict(true, null, helper);
#endif
        }

        internal static bool IsUnderProgramFiles(string dir)
        {
            string full = Path.GetFullPath(dir)
                .TrimEnd(Path.DirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            foreach (var folder in new[]
            {
                Environment.SpecialFolder.ProgramFiles,
                Environment.SpecialFolder.ProgramFilesX86
            })
            {
                string root = Environment.GetFolderPath(folder);
                if (string.IsNullOrWhiteSpace(root)) continue;
                string rootFull = Path.GetFullPath(root)
                    .TrimEnd(Path.DirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                if (full.StartsWith(rootFull,
                        StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        internal static bool HasReparseComponent(string path)
        {
            string? current = Path.GetFullPath(path);
            while (!string.IsNullOrEmpty(current))
            {
                try
                {
                    if ((File.GetAttributes(current)
                            & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
                catch (Exception ex) when (ex is IOException
                    or UnauthorizedAccessException)
                {
                    return true; // unreadable component: fail closed
                }
                current = Path.GetDirectoryName(current);
            }
            return false;
        }

        // Pure ACL decision (unit-tested): any Allow rule granting a
        // write-ish right to Everyone / Authenticated Users / Users /
        // the current user makes the target user-writable.
        internal static bool RulesAllowUserWrite(
            IEnumerable<(WellKnownSidType? WellKnown, bool IsCurrentUser,
                FileSystemRights Rights, bool Allow)> rules)
        {
            const FileSystemRights write = FileSystemRights.WriteData
                | FileSystemRights.AppendData
                | FileSystemRights.WriteAttributes
                | FileSystemRights.WriteExtendedAttributes
                | FileSystemRights.Delete
                | FileSystemRights.DeleteSubdirectoriesAndFiles
                | FileSystemRights.ChangePermissions
                | FileSystemRights.TakeOwnership;
            foreach (var rule in rules)
            {
                if (!rule.Allow || (rule.Rights & write) == 0) continue;
                if (rule.IsCurrentUser
                    || rule.WellKnown is WellKnownSidType.WorldSid
                        or WellKnownSidType.AuthenticatedUserSid
                        or WellKnownSidType.BuiltinUsersSid)
                    return true;
            }
            return false;
        }

        private static bool IsUserWritable(string path)
        {
            try
            {
                FileSystemSecurity security = Directory.Exists(path)
                    ? new DirectoryInfo(path).GetAccessControl()
                    : new FileInfo(path).GetAccessControl();
                using var identity = WindowsIdentity.GetCurrent();
                var rules = new List<(WellKnownSidType?, bool,
                    FileSystemRights, bool)>();
                foreach (FileSystemAccessRule rule in
                    security.GetAccessRules(true, true,
                        typeof(SecurityIdentifier)))
                {
                    var sid = (SecurityIdentifier)rule.IdentityReference;
                    WellKnownSidType? wellKnown = null;
                    foreach (var candidate in new[]
                    {
                        WellKnownSidType.WorldSid,
                        WellKnownSidType.AuthenticatedUserSid,
                        WellKnownSidType.BuiltinUsersSid
                    })
                        if (sid.IsWellKnown(candidate)) wellKnown = candidate;
                    rules.Add((wellKnown,
                        identity.User != null && sid.Equals(identity.User),
                        rule.FileSystemRights,
                        rule.AccessControlType == AccessControlType.Allow));
                }
                return RulesAllowUserWrite(rules);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return true; // ACL unreadable: fail closed
            }
        }

        private static bool HasCodeSigningEku(string path)
        {
            try
            {
#pragma warning disable SYSLIB0057
                using var raw = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
                using var cert = new X509Certificate2(raw);
                foreach (var ext in cert.Extensions)
                {
                    if (ext is X509EnhancedKeyUsageExtension eku)
                        foreach (var oid in eku.EnhancedKeyUsages)
                            if (oid.Value == CodeSigningEku) return true;
                }
                return false;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return false;
            }
        }

        internal static bool VersionsMatch(string app, string helper)
        {
            try
            {
                var a = FileVersionInfo.GetVersionInfo(app);
                var h = FileVersionInfo.GetVersionInfo(helper);
                return a.FileMajorPart == h.FileMajorPart
                    && a.FileMinorPart == h.FileMinorPart
                    && a.FileBuildPart == h.FileBuildPart;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return false;
            }
        }
    }
}
