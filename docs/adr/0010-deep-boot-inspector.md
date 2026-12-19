# ADR 0010 — Deep Boot Inspector

Status: accepted (Slice 3, Gemini Phase B + user permission gate
2026-12-19 for exactly three BatchActionIds).

## Decision

Boot entries are inspected by an independent module
(`Services/Optimization/Boot/`) covering Registry Run/RunOnce
(HKCU/HKLM, 64/32-bit views, StartupApproved Run/Run32), Startup
folders (user/common), Scheduled Tasks with Boot/Logon triggers,
auto-start services and Explorer shell extensions. Services, shell
extensions and RunOnce are read-only in this slice; service management
belongs to Slice 6.

Every toggle is a write-ahead transaction. User scope executes
directly; system scope executes through the Batch Elevated Helper
with one UAC prompt and a restore point as step 0. Exactly three
production actions exist: `boot.run-approved.set`,
`boot.startup-folder-approved.set`, `boot.scheduled-task.set-enabled`.
Handlers verify the entry exists, refuse 0x06 system-managed values,
Microsoft scheduled tasks and red-listed targets, and derive every
registry path from enums. Files are never moved or deleted; the
StartupApproved bytes are the reversible state, restored byte-for-byte
(Missing deletes the value). System rollback restores all entries in
one grouped batch (one UAC) via `IGroupedStateRestorer`.

Signature checks use WinVerifyTrust with cache-only URL retrieval so
scans never hit the network; results cache by path and mtime.
Generic hosts (cmd, PowerShell, rundll32, wscript, mshta) are at
least Caution with the full command shown. No per-entry boot
milliseconds are invented; Event 101 is deferred to Slice 10.

## Consequences

The old grouped startup lists are replaced by the independent
BootInspectorView; MainWindow keeps only its boot summary counts.
Task Scheduler COM is isolated behind `IScheduledTaskBootProvider`
with explicit COM release, so classification and rollback rules test
against fakes. Manual checks still needed on a real machine: COM
task enumeration, Run32 approved mapping, and two-account ACL
behavior inherited from Slice 2.
