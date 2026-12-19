# ADR 0008 — Transaction Ledger

Status: accepted (Slice 1, Gemini Phase B decisions)

## Context
Every future optimization slice (Services, Tweaks, Profiles, Gaming)
mutates system state. Tempo promises one-click restore, so the original
state must be recorded before mutation (write-ahead), survive crashes,
and never promise to reverse the irreversible (file deletion is
documented only, `IsReversible=false`).

## Decisions
- **Location:** `%LocalAppData%\Tempo\transactions`, one JSON file per
  transaction (`tx-{guid:N}.json`), schemaVersion 1. The interactive
  user is writer and reader. The ledger deliberately does NOT live in
  the elevated IPC channel (`%ProgramData%\Tempo`, ADR 0004): a
  user-writable file that an elevated helper later trusts would be a
  local privilege-escalation vector. The elevated helper (Slice 2)
  receives restricted Action IDs, never ledger contents.
- **Atomic writes:** temp file in the same directory, `Flush(true)`,
  `File.Replace` with one `.bak` generation, reparse-point refusal.
- **Integrity:** SHA-256 content hash per file. This is corruption and
  tamper *detection* only — it is not security against the same user
  account, who can recompute the hash. Corrupt or hash-mismatched files
  are quarantined (`.corrupt-{timestamp}`), shown as damaged, and never
  executed.
- **States:** Pending, Committed, PartiallyApplied, RolledBack,
  RollbackFailed, Interrupted. Partial failure stops execution, marks
  remaining steps NotAttempted, and never auto-rolls back; the user
  explicitly chooses. Rollback is idempotent and resumable per entry.
- **Single active transaction** across processes via a named Mutex
  (per-user SID). `AbandonedMutexException` means the previous owner
  crashed; it is treated as acquired and triggers crash recovery:
  Pending from a dead session becomes Interrupted (nothing applied) or
  PartiallyApplied (some entries applied). Recovery never locks the
  gate forever and never auto-rolls back.
- **Retention:** 50 transactions. Pruning deletes only closed records
  (RolledBack first, then oldest Committed). Pending, PartiallyApplied,
  RollbackFailed, Interrupted, and Corrupt records are never pruned.
- **Typed state:** `StateValue` discriminated kinds (missing, text,
  dword, binary, multiText). Missing restores by deletion.
- **No production restorer in Slice 1.** The engine ships contracts
  (`IStateRestorer`) plus full fakes in tests. A generic registry-value
  restorer is deferred to Slice 2/5, before ActionAllowlist/Red-List
  enforcement exists to constrain it.
- **Restore Point:** `SRSetRestorePointW` lazily via P/Invoke, only
  when already elevated. Outcomes are honest warnings, never blockers:
  CreatedOrRecent (Windows may reuse a point from the last 24 hours),
  SkippedNotElevated, SkippedDisabled, Failed. Tempo never writes
  `SystemRestorePointCreationFrequency`. Actual creation moves to the
  Batch Elevated Helper in Slice 2.

## Consequences
Later slices register restorers per ActionId and record write-ahead
entries through one small interface; the ledger, recovery, and history
UI stay in `Services/Optimization/Transactions`, `ViewModels`, and
`Views` without growing the existing God classes.
