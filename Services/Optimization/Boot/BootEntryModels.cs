using System;
using System.Collections.Generic;

namespace Tempo.Services.Optimization.Boot
{
    public enum BootSourceKind
    {
        RegistryRun,
        RegistryRunOnce,
        StartupFolder,
        ScheduledTask,
        AutoStartService,
        ShellExtension
    }

    public enum BootScope { User, System }

    public enum BootClassification { Safe, Caution, Protected }

    public enum BootSignatureStatus
    {
        NotChecked,
        SignedMicrosoft,
        SignedThirdParty,
        Unsigned,
        InvalidSignature,
        TargetMissing,
        Unparseable
    }

    public sealed record PublisherInfo(
        BootSignatureStatus Status, string? Publisher = null)
    {
        public static readonly PublisherInfo NotChecked =
            new PublisherInfo(BootSignatureStatus.NotChecked);
    }

    /// <summary>One boot entry from any source. Identity is
    /// (Source, Scope, View, Key): the same name in HKCU, HKLM 64-bit
    /// and HKLM 32-bit are three distinct entries.</summary>
    public sealed record BootEntry(
        string Name,
        BootSourceKind Source,
        BootScope Scope,
        string View,
        string Key,
        string Command,
        string? TargetPath,
        string? Arguments,
        bool IsEnabled,
        bool IsSystemManaged = false,
        bool IsGenericHost = false,
        bool IsOrphan = false,
        bool IsSystemPrincipal = false,
        byte[]? ApprovedBytes = null,
        bool IsOtherUserPrincipal = false)
    {
        public string Id => Source + "|" + Scope + "|" + View + "|" + Key;

        public PublisherInfo Publisher { get; init; } = PublisherInfo.NotChecked;
        public BootClassification Classification { get; init; }
            = BootClassification.Caution;
        public string ClassificationReason { get; init; } = string.Empty;

        /// <summary>Sources Tempo never toggles in this slice: services
        /// (Slice 6), shell extensions and RunOnce are read-only.</summary>
        public bool IsReadOnlySource =>
            Source == BootSourceKind.AutoStartService
            || Source == BootSourceKind.ShellExtension
            || Source == BootSourceKind.RegistryRunOnce;

        public bool CanToggle =>
            !IsReadOnlySource
            && Classification != BootClassification.Protected
            && !IsSystemManaged;
    }

    public sealed record BootSourceError(string Source, string Error);

    public sealed record BootScanResult(
        IReadOnlyList<BootEntry> Entries,
        IReadOnlyList<BootSourceError> Errors)
    {
        /// <summary>True when any source failed or timed out: the list
        /// is honest partial data, never presented as complete.</summary>
        public bool IsPartial => Errors.Count > 0;
    }

    public sealed record BootToggleChange(BootEntry Entry, bool DesiredEnabled);

    public sealed record BootPreview(
        IReadOnlyList<BootToggleChange> Changes,
        bool RequiresAdmin,
        int CautionCount);

    public enum BootApplyStatus
    {
        Applied,
        PartiallyApplied,
        Cancelled,
        Rejected,
        Failed,
        UnknownOutcome
    }

    public sealed record BootApplyResult(
        BootApplyStatus Status,
        Guid? TransactionId,
        string? Error = null,
        bool PortableWarning = false);
}
