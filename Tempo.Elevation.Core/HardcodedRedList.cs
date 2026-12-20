using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Tempo.Services.Elevation
{
    public enum RedListTargetKind
    {
        Generic = 0,
        Service,
        Startup,
        Debloat,
        PrivacyTweak,
        CleanerPath,
        BatchStep
    }

    public sealed record RedListValidationResult(bool IsAllowed, string? Reason = null)
    {
        public static RedListValidationResult Allowed() => new(true, null);
        public static RedListValidationResult Blocked(string reason) => new(false, reason);
    }

    /// <summary>
    /// Single authoritative red-list shared across the UI/services layer and the
    /// elevated helper via Tempo.Elevation.Core. Rejects the 27 critical Windows
    /// services, protected security/system fragments, dangerous paths, and banned
    /// operations regardless of case or surrounding whitespace.
    /// </summary>
    public static class HardcodedRedList
    {
        private static readonly HashSet<string> CriticalServiceSet =
            new(StringComparer.OrdinalIgnoreCase)
            {
                // Defender / security
                "WinDefend", "SecurityHealthService", "Sense",
                // Windows Update / servicing
                "wuauserv", "UsoSvc", "TrustedInstaller", "CryptSvc",
                // Firewall / networking
                "mpssvc", "BFE", "Dhcp", "Dnscache", "NlaSvc", "Netman",
                // Audio
                "AudioSrv", "AudioEndpointBuilder",
                // Core system
                "RpcSs", "DcomLaunch", "LSM", "SamSs", "EventLog",
                "PlugPlay", "Power", "ProfSvc", "Schedule", "Winmgmt",
                "UserManager", "SystemEventsBroker"
            };

        private static readonly string[] ProtectedFragmentList =
        {
            @"windows defender",
            @"windowsupdate",
            @"windows update",
            @"firewall",
            @"tcpip",
            @"memory management",
            @"currentcontrolset\services",
            @"pagefile",
            @"disabledefender",
            @"disablewindowsupdate",
            @"disablefirewall",
            @"registrycleaner",
            @"registry cleaner",
            @"resetbase"
        };

        private static readonly string[] CompactBannedList =
        {
            "disabledefender",
            "disablewindowsupdate",
            "disablefirewall",
            "registrycleaner",
            "windowsdefender",
            "pagefile",
            "resetbase"
        };

        private static readonly HashSet<string> BannedOperationTokenSet =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "resetbase",
                "defrag",
                "retrim",
                "ssdtrim",
                "trim"
            };

        private static readonly string[] ProtectedCleanerPathSegments =
        {
            @"\windows\system32\",
            @"\windows\syswow64\",
            @"\windows\winsxs\",
            @"\windows\servicing\",
            @"\windows\prefetch\readyboot\",
            @"\program files\windows defender\",
            @"\program files (x86)\windows defender\",
            @"\programdata\microsoft\windows defender\",
            @"\boot\"
        };

        private static readonly string[] ProtectedDebloatExactOrPrefixes =
        {
            "microsoft.sechealthui",
            "microsoft.windowsdefender",
            "microsoft.windowsstore",
            "microsoft.storepurchaseapp",
            "microsoft.desktopappinstaller",
            "microsoft.microsoftedge",
            "microsoft.edge",
            "microsoftwindows.client.",
            "windows."
        };

        private static readonly char[] TokenSeparators =
        {
            '\\', ':', ';', ',', ' ', '\t', '|', '=', '-', '_'
        };

        public static IReadOnlySet<string> CriticalServices => CriticalServiceSet;

        public static IReadOnlyList<string> ProtectedFragments => ProtectedFragmentList;

        public static IReadOnlySet<string> BannedOperationTokens => BannedOperationTokenSet;

        public static bool IsCriticalService(string? serviceName)
        {
            if (string.IsNullOrWhiteSpace(serviceName))
                return false;

            string normalized = Normalize(serviceName);
            if (CriticalServiceSet.Contains(normalized))
                return true;

            foreach (string token in normalized.Split(
                         new[] { '\\', ':', ' ', '\t', '|', '=' },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                if (CriticalServiceSet.Contains(token))
                    return true;
            }

            return false;
        }

        public static bool IsRedListed(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            string normalized = Normalize(value);
            foreach (string fragment in ProtectedFragmentList)
            {
                if (normalized.Contains(fragment, StringComparison.Ordinal))
                    return true;
            }

            string compact = new string(normalized.Where(char.IsAsciiLetterOrDigit).ToArray());
            foreach (string banned in CompactBannedList)
            {
                if (compact.Contains(banned, StringComparison.Ordinal))
                    return true;
            }

            foreach (string token in normalized.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries))
            {
                if (CriticalServiceSet.Contains(token) || BannedOperationTokenSet.Contains(token))
                    return true;
            }

            return false;
        }

        public static RedListValidationResult ValidateCleanerPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return RedListValidationResult.Blocked("Cleaner path cannot be empty.");

            string trimmed = path.Trim();
            if (trimmed.Any(char.IsControl))
                return RedListValidationResult.Blocked("Cleaner path contains control characters.");

            if (trimmed.StartsWith(@"\\", StringComparison.Ordinal)
                || trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                return RedListValidationResult.Blocked("UNC paths are never valid cleaner targets.");
            }

            string normalized = Normalize(trimmed);
            if (HasTraversalSegment(normalized))
                return RedListValidationResult.Blocked("Path traversal is forbidden in cleaner targets.");

            if (IsDriveOrWindowsRoot(normalized))
                return RedListValidationResult.Blocked("Drive roots and the Windows root directory cannot be cleaned.");

            string withTrailingSlash = normalized.EndsWith('\\') ? normalized : normalized + "\\";
            foreach (string protectedSegment in ProtectedCleanerPathSegments)
            {
                if (withTrailingSlash.Contains(protectedSegment, StringComparison.Ordinal))
                    return RedListValidationResult.Blocked("Path falls inside a protected Windows directory.");
            }

            if (IsRedListed(trimmed))
                return RedListValidationResult.Blocked("Path matches a red-listed system or security target.");

            return RedListValidationResult.Allowed();
        }

        public static RedListValidationResult ValidateTarget(
            RedListTargetKind kind,
            string? targetId,
            string? secondaryContext = null)
        {
            if (kind == RedListTargetKind.CleanerPath)
                return ValidateCleanerPath(targetId);

            if (string.IsNullOrWhiteSpace(targetId))
                return RedListValidationResult.Blocked("Target identifier cannot be empty.");

            if (targetId.Any(char.IsControl)
                || (secondaryContext != null && secondaryContext.Any(char.IsControl)))
            {
                return RedListValidationResult.Blocked("Target contains control characters.");
            }

            if (IsRedListed(targetId) || IsRedListed(secondaryContext))
                return RedListValidationResult.Blocked("Target matches a red-listed service, fragment, or operation.");

            switch (kind)
            {
                case RedListTargetKind.Service:
                    if (IsCriticalService(targetId))
                        return RedListValidationResult.Blocked("Target is a protected critical Windows service.");
                    break;

                case RedListTargetKind.Startup:
                {
                    string normTarget = Normalize(targetId);
                    string? normSecondary = secondaryContext != null ? Normalize(secondaryContext) : null;
                    if (IsProtectedMicrosoftTask(normTarget)
                        || (normSecondary != null && IsProtectedMicrosoftTask(normSecondary)))
                    {
                        return RedListValidationResult.Blocked("Microsoft system scheduled tasks are protected.");
                    }
                    break;
                }

                case RedListTargetKind.Debloat:
                {
                    string normPkg = Normalize(targetId);
                    foreach (string prefix in ProtectedDebloatExactOrPrefixes)
                    {
                        if (prefix.EndsWith('.')
                            ? normPkg.StartsWith(prefix, StringComparison.Ordinal)
                            : normPkg.Equals(prefix, StringComparison.Ordinal))
                        {
                            return RedListValidationResult.Blocked("Core Windows or security Appx package is protected.");
                        }
                    }
                    break;
                }
            }

            return RedListValidationResult.Allowed();
        }

        public static RedListValidationResult ValidateBatchStep(BatchStep? step)
        {
            if (step == null)
                return RedListValidationResult.Blocked("Batch step cannot be null.");

            if (IsRedListed(step.TargetId))
                return RedListValidationResult.Blocked("Step touches a red-listed target.");

            foreach (var param in step.Parameters.Values)
            {
                if (param.ValueKind == JsonValueKind.String && IsRedListed(param.GetString()))
                    return RedListValidationResult.Blocked("Step touches a red-listed target.");
            }

            if (string.Equals(step.ActionId, BatchActionAllowlist.ServiceStartupTypeActionId, StringComparison.Ordinal)
                && IsCriticalService(step.TargetId))
            {
                return RedListValidationResult.Blocked("Step touches a red-listed target.");
            }

            return RedListValidationResult.Allowed();
        }

        private static string Normalize(string value)
            => value.Trim().ToLowerInvariant().Replace('/', '\\');

        private static bool HasTraversalSegment(string normalized)
        {
            foreach (string segment in normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment == "..")
                    return true;
            }
            return false;
        }

        private static bool IsDriveOrWindowsRoot(string normalized)
        {
            string trimmed = normalized.TrimEnd('\\');
            if (trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
                return true;
            if (trimmed.Length == 0)
                return true;
            if (trimmed.EndsWith(":\\windows", StringComparison.Ordinal) || trimmed.Equals("\\windows", StringComparison.Ordinal))
                return true;
            return false;
        }

        private static bool IsProtectedMicrosoftTask(string normalized)
        {
            return normalized.Contains(@"\microsoft\windows\", StringComparison.Ordinal)
                   || normalized.EndsWith(@"\microsoft\windows", StringComparison.Ordinal)
                   || normalized.Equals(@"\microsoft", StringComparison.Ordinal)
                   || normalized.EndsWith(@"|\microsoft", StringComparison.Ordinal);
        }
    }
}
