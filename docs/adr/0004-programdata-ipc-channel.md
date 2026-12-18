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
