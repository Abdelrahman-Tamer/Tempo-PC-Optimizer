# ADR 0002 — Cleanup Allowlist, 24-Hour Cutoff, and Sensitive-Location Opt-In

- Status: Accepted (PR #2, v2.3.0)
- Date: 2026-12-19
- Covers audit findings: P0 #1, P0 #2, P0 #3, P1 #7, P1 #16

## Context

Phase 1 found four destructive-action hazards:

1. End Task killed processes by name (`GetProcessesByName`), so every
   same-name instance on the machine died, including ones never displayed,
   and the result counted processes that had not actually exited.
2. Temp cleanup trusted `TEMP`/`TMP` environment values as deletion roots
   and `IsSafePath` was a denylist: anything not explicitly forbidden was
   deletable, permanently, with the documented 24-hour cutoff disabled at
   every production call site.
3. Elevated cleanup deleted sensitive system locations by default
   (`Prefetch`, `SoftwareDistribution\Download`, `Logs\CBS`, `Minidump`,
   WER) with no cutoff and no rollback.
4. Protected-process checks were name-only, so a same-name executable in a
   user folder inherited system protection; and deletion re-checked only
   the leaf path, leaving a junction-swap (TOCTOU) gap through ancestors.

## Decision

1. **Verified process identity.** Each displayed card captures exact
   `ProcessIdentity` snapshots (PID, start time, executable path, name,
   session). End Task shows a confirmation with the exact displayed instance
   count, re-verifies PID + start time + path immediately before
   terminating, and counts freed memory only for instances that actually
   exited. Same-name processes that were not displayed are never targeted.
2. **Path + session protection.** A process is protected only when its name
   is a known system process *and* it runs from an expected system location
   (Windows or Program Files) or in session 0. The same rule gates the
   RAM-trim exclusion list.
3. **Allowlist deletion.** `IsSafePath` now allows deletion only strictly
   under known Temp/Cache roots (per-user Temp, Windows Temp, crash dumps,
   shader caches, browser/dev caches). `TEMP`/`TMP` values are trusted only
   when they point at the expected Temp folders; redirected values and UNC
   shares are ignored, never followed.
4. **24-hour cutoff everywhere.** Every production enumeration (Quick Clean,
   browser/dev cache flush, scan, elevated helper) applies
   `apply24HourCutoff: true`, based on last-write time, so scan numbers match
   what cleanup will actually delete.
5. **Ancestor reparse check at delete time.** Immediately before deleting,
   every ancestor directory is checked for a junction/symlink; a reparse
   ancestor refuses the delete, closing the swap-after-enumeration gap.
6. **Sensitive locations behind opt-in.** `Prefetch`,
   `SoftwareDistribution\Download`, `Logs\CBS`, `Minidump`, and WER are out
   of default Quick Clean (including the elevated helper). They are cleaned
   only when the user checks the explicit opt-in and accepts a separate
   confirmation explaining the risks. `Prefetch\ReadyBoot` remains
   undeletable even with opt-in.

## Consequences

- Quick Clean frees less by default (recent files and sensitive locations
  survive). This is intentional: the previous numbers were partly obtained
  by deleting things the user never agreed to lose.
- If the allowlist proves too narrow for a legitimate cache location, it is
  widened by adding an explicit root in a later PR — never by returning to a
  denylist.
- A user profile or Temp folder reached through a junction will be refused
  (fail closed) rather than followed.
- No data-format changes; reverting this PR restores previous behavior.
