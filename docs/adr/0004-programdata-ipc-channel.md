# ADR 0004 — Elevated IPC channel in ProgramData with ACL + reparse validation

Status: Accepted (PR #5, v2.3.0). Covers P1 #6, #8, #14, #15.

## Context

The elevated helper is the same EXE relaunched with `runas`. It returned
the system-clean result by writing `system-clean-result.json` into the
elevated account's `%AppData%\Tempo`. When UAC was approved with a
different administrator account than the interactive user, that path was
unreachable and the result was silently lost (P1 #14). The write also
followed whatever was at the path, so a junction/symlink planted in the
result path could redirect an elevated write (P1 #6). Separately, the
helper accepted any StartupApproved marker byte except `0x06`, accepted
the `StartupFolder` subkey, created approved entries for names that were
not startup entries at all, and ignored extra arguments on some commands
(P1 #8). Startup listing deduped by name across HKCU/HKLM, ignored the
entry's scope when reading approved state, reported a missing executable
as "Disabled", and zeroed the original 12-byte StartupApproved value on
toggle (P1 #15).

## Decision

- One result channel: `%ProgramData%\Tempo\system-clean-result.json`
  (`Services/ElevatedIpcChannel.cs`), used by the elevated writer
  (`App.xaml.cs`) and the unelevated reader (`CleanupService.cs`). The
  boot-measure cache uses the same channel directory; there is no
  fallback into an account's `%AppData%`.
- Every existing component of the channel path is checked for a reparse
  point before writing or reading; a planted junction makes the helper
  exit non-zero and the parent refuse the result.
- Protected DACL on directory and file: Administrators/SYSTEM full
  control; Users read, plus delete-child on the directory so the parent
  can clear a stale result. Users cannot create or replace files in the
  channel.
- Helper tightening (`ElevatedHelperValidation`, pure and unit-tested):
  strict argument counts for all four commands; `--set-approved` accepts
  only marker bytes `0x02`/`0x03`, only the `Run`/`Run32` approved
  subkeys (no `StartupFolder`), and only names that already exist in the
  corresponding Run key. The existing `0x06` system-managed protection
  (cannot forge, cannot overwrite) is preserved.
- Startup identity is `(hive, view, name)`; approved state is read from
  the entry's own hive/view only; a missing executable is reported as
  Missing, not Disabled; toggles preserve the original StartupApproved
  bytes and change only the marker.

## Consequences

- Old and new versions cannot exchange results during an update; accepted
  because the helper is the same EXE as the parent.
- A standard user who pre-creates `%ProgramData%\Tempo` before first
  elevated run can make the ACL step fail; the helper then fails honestly
  (non-zero exit, no result) instead of writing into a user-controlled
  directory. Removing that folder restores normal operation.
- Residual: result contents (counts/bytes) are readable by any local
  user. They contain no paths or personal data.
- Full closure of the elevated-helper surface (signed helper in
  Program Files) remains deferred to ADR 0005 / v3.0.

## Update — Slice 2: Batch Elevated Helper (v3/dev)

Status: Accepted (Gemini Phase B amendments; user permission gate
approved 2026-12-19). One UAC prompt executes a whole batch plan;
there is still no permanent service and no `requireAdministrator` UI.

- **Commands:** `--run-batch <planGuid:N> <planSha256>` and the rare
  bootstrap fallback `--init-batch-channel` join the four legacy
  commands, which are untouched and unmigrated. Exit codes 40–49:
  40 plan missing/expired, 41 hash mismatch, 42 plan rejected
  (contract/allowlist/red-list), 43 step failed with result written,
  44 result write failed, 45 channel unavailable.
- **Plan channel:** `%ProgramData%\Tempo\batch\plan-{guid}.json`,
  written by the interactive app with `CreateNew` + flush. The helper
  re-hashes the file and compares (fixed-time) against the launch
  argument before parsing; any edit between UAC consent and read
  refuses the batch. Plans expire after 5 minutes, cap at 256 KB and
  64 steps, and are deleted by the helper. No separate bootstrap UAC
  in the normal flow: the interactive app creates the directory and
  the helper restricts its ACL after consent (Administrators/SYSTEM
  full; Authenticated Users create-file + traverse + read-attributes
  only — no list, no delete-child, nothing inherits onto files).
  `--init-batch-channel` runs only when directory creation is denied,
  e.g. the legacy read-only channel ACL already exists.
- **Allowlist:** closed `BatchActionId` enum; the sole production
  action in Slice 2 is `system.restore-point.create` (step 0 inside
  the same UAC, honest CreatedOrRecent/SkippedDisabled/Failed, the
  creation-frequency value is never written). Test actions
  (`batch.test.*`) are banned from the Release binary — they exist
  only as fake handlers injected by tests, and the production
  registry rejects them. No arbitrary registry path, shell command,
  file path, or service name exists in the contract; parameters are
  primitive JSON validated per handler, whole-plan, before execution.
- **Red-list:** `HardcodedRedList` inside the helper rejects targets
  or string parameters naming Defender/Update/Firewall/networking/
  audio/core services, protected registry areas, pagefile, or banned
  operations, even if a future allowlist entry were careless.
- **Optimistic concurrency:** each step carries `expectedBefore` from
  the write-ahead ledger entry; the helper re-reads current state and
  rejects the step (`state-changed`) instead of mutating over a state
  the user never previewed. First failure stops the batch; remaining
  steps are `NotAttempted`; no silent auto-rollback.
- **Ledger boundary:** the helper never reads or writes
  `%LocalAppData%` or the transaction ledger (ADR 0008). It writes
  `result-{guid}.json` (per-step before/after/status) in the batch
  channel; the interactive app records it. UAC refusal closes the
  transaction as `Cancelled` with the record kept. A result orphaned
  by an interactive crash is imported by GUID at next startup before
  crash recovery; timeout leaves the transaction Pending for that
  recovery and never claims success.
- **Deferred restore point:** `RestorePointMode.DeferredToElevatedHelper`
  in `BeginAsync` + `RecordRestorePointResultAsync` before commit; an
  unrecorded deferred outcome commits honestly as Failed.
- **Portable warning:** running outside Program Files warns (does not
  block) until Slice 12 ships the signed Program Files helper.
- **Manual check (not CI-provable):** the batch-directory ACL with two
  different accounts (interactive user vs. different UAC admin) must
  be verified on a real Windows machine: plan creation, result read,
  and plan deletion. CI proves the contract, hash, allowlist,
  red-list, reparse refusal, and ledger integration with ACLs off.
