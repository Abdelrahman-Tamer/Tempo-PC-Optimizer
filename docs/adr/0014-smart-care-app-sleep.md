# ADR 0014 — Smart Care, App Sleep & weekly scan reminder

Status: Accepted (Slice 7, Gemini Phase B decisions 2026-12-19)

## Context

Cleaner (Slice 4) and Profiles (Slice 6) each owned a batch, so
running both could open more than one UAC. Legacy QuickClean still
deleted silently with no preview or ledger. There was no App Sleep,
no dev-cache categories in the cleaner, and no scheduled maintenance.

## Decision

- Smart Care is a thin coordinator over existing modules. Step
  providers (`BuildSystemSteps` in Cleaner/Profile executors) return
  the same ledger entries and batch steps the standalone executors
  record; Smart Care combines them into one batch, one UAC, one
  system transaction, then one user transaction. Refusing UAC stops
  everything before any user change.
- Default selection is safe cleaner categories + Balanced only.
  Boot is a read-only summary with a pointer to Deep Boot Inspector.
  DISM, debloat, conditional services, dev caches and sleep are
  never default. No health score.
- Silent QuickClean UI/Tray paths are replaced: cleaning goes
  through Smart Care scan/preview/confirm. Memory Trim remains a
  separate explicit momentary action.
- Dev caches are closed opt-in cleaner categories (npm `_cacache`,
  pip cache, NuGet `v3-cache`), 24h cutoff + scan fingerprint,
  skipped whole when a related tool runs. NuGet global packages,
  pnpm/Gradle/Maven/Cargo stores are never touched.
- App Sleep is manual runtime quieting (EcoQoS + BelowNormal) for
  exact instances pinned by PID + creation time + path, current
  session only. Foreground, Session 0, protected, elevated/unknown,
  anti-cheat and UWP processes are excluded (Windows PLM already
  suspends UWP; Slice 5 covers its background setting). No watcher.
  Wake restores captured priority/EcoQoS masks; a recycled PID is
  never touched.
- Weekly maintenance is opt-in scan + reminder only
  (`--smart-care-scan`, interactive user, no UAC, no apply/delete
  path). Disabling removes the task; a stale portable path is
  reported for repair.
- No new BatchActionId: the production registry stays at eight.

## Consequences

One UAC for combined system work, honest partial results per
section, and no silent deletion anywhere in the UI. Manual checks
remain: EcoQoS/Wake on real apps, task creation/run, dev cache
during a build, WPF Arabic RTL narrow window.
