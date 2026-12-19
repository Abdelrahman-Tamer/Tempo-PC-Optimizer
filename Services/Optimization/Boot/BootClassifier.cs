using System;
using Tempo.Services.Elevation;

namespace Tempo.Services.Optimization.Boot
{
    /// <summary>
    /// Safe / Caution / Protected classification. Protected always
    /// wins: read-only sources, system-managed entries, Microsoft
    /// scheduled tasks, red-listed targets and validly Microsoft-signed
    /// payloads are never toggled by Tempo. A generic host never earns
    /// Safe from its own Microsoft signature. Missing information
    /// never promotes an entry to Safe.
    /// </summary>
    public static class BootClassifier
    {
        private static readonly string[] SecurityKeywords =
        {
            "antivirus", "anti-virus", "defender", "security", "firewall",
            "backup", "onedrive", "dropbox", "googledrive", "vpn"
        };

        public static (BootClassification Classification, string Reason)
            Classify(BootEntry entry)
        {
            if (entry.Source == BootSourceKind.AutoStartService)
                return (BootClassification.Protected, "BootReasonServiceSlice6");
            if (entry.Source == BootSourceKind.ShellExtension)
                return (BootClassification.Protected, "BootReasonShellExtReadOnly");
            if (entry.Source == BootSourceKind.RegistryRunOnce)
                return (BootClassification.Protected, "BootReasonRunOnce");
            if (entry.IsSystemManaged)
                return (BootClassification.Protected, "BootReasonSystemManaged");
            if (entry.Source == BootSourceKind.ScheduledTask
                && IsMicrosoftTaskPath(entry.Key))
                return (BootClassification.Protected, "BootReasonMicrosoftTask");
            if (entry.IsOtherUserPrincipal)
                return (BootClassification.Protected, "BootReasonOtherUserTask");
            if (HardcodedRedList.IsRedListed(entry.Name)
                || HardcodedRedList.IsRedListed(entry.TargetPath)
                || HardcodedRedList.IsRedListed(entry.Command))
                return (BootClassification.Protected, "BootReasonRedList");
            if (!entry.IsGenericHost
                && entry.Publisher.Status == BootSignatureStatus.SignedMicrosoft)
                return (BootClassification.Protected, "BootReasonMicrosoftSigned");

            if (entry.IsGenericHost)
                return (BootClassification.Caution, "BootReasonGenericHost");
            if (entry.IsOrphan)
                return (BootClassification.Caution, "BootReasonOrphan");
            if (entry.Publisher.Status == BootSignatureStatus.Unsigned
                || entry.Publisher.Status == BootSignatureStatus.InvalidSignature)
                return (BootClassification.Caution, "BootReasonUnsigned");
            if (entry.Publisher.Status == BootSignatureStatus.Unparseable
                || entry.Publisher.Status == BootSignatureStatus.NotChecked)
                return (BootClassification.Caution, "BootReasonUnknownPublisher");
            string haystack = (entry.Name + " " + entry.Command)
                .ToLowerInvariant();
            foreach (string keyword in SecurityKeywords)
            {
                if (haystack.Contains(keyword, StringComparison.Ordinal))
                    return (BootClassification.Caution, "BootReasonSecurityApp");
            }
            if (entry.Scope == BootScope.System)
                return (BootClassification.Caution, "BootReasonSystemScope");
            if (entry.IsSystemPrincipal)
                return (BootClassification.Caution, "BootReasonSystemPrincipal");

            return (BootClassification.Safe, "BootReasonSignedThirdParty");
        }

        public static bool IsMicrosoftTaskPath(string? taskPath)
            => taskPath != null && taskPath.StartsWith(
                @"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase);
    }
}
