# ADR 0011: Smart Cleaner & Privacy (Slice 4)

## Decision
Independent Cleaner module (`Services/Optimization/Cleaner`) with a
closed category catalog, dry-run preview, and transactional execution.
The old Temp/Recycle/Browser buttons are replaced by
`SmartCleanerView`; automatic QuickClean elsewhere is untouched, and
the legacy elevated commands stay until a later slice.

## Binding rules
- Exactly two new batch actions: `clean.system-category.purge` and
  `clean.dism.component-cleanup` (user-approved 2026-12-19). Plans
  carry a category enum, never a path; the helper re-derives roots.
- Dry-run fingerprint is `scannedAtUtc + cutoffHours`. A file is
  deleted only if creation and last-write are at or before the scan,
  the cutoff passes, and no reparse point appears in the file or any
  ancestor component. Files created after the scan survive the round.
- Deletion is irreversible and honest about it: ledger entries are
  documentation-only (`IsReversible=false`), no restore point is
  requested for cache purge, and the confirmation says so. Only
  privacy registry traces (RunMRU/TypedPaths/RecentDocs/
  WordWheelQuery) are reversible, with value kinds preserved.
- Safe defaults: user temp and browser cache (24h cutoff) are
  pre-selected. Cookies/history (logout warning), thumbnail cache,
  Recycle Bin, Recent/Jump Lists, system categories, and DISM are
  opt-in, default off. Passwords, bookmarks, and extensions are never
  rooted. Recent/Jump Lists are deleted directly, no quarantine copy.
- Browsers are never killed, including background mode: a running
  browser (matched by executable path, not name alone) skips its
  categories. Explorer is never killed for thumbnail cache; locked
  files are skipped and reported.
- Windows Update download cache: files older than 24h only, the
  update service is never stopped, reboot-pending indicators reject
  the category, locked files are skipped.
- DISM is independent opt-in, analyze and cleanup as two steps of
  one batch/transaction (one UAC; the runner stops at the first
  failed step, so cleanup never follows a failed analyze), fixed
  `System32\dism.exe` with `UseShellExecute=false`, no `/ResetBase`,
  explicit 20-minute BatchLauncher long timeout (other batches keep
  the 3-minute cap), and the DISM process is never killed on timeout.
- Scan cap 30s per category with honest partial results. Sizes are
  logical bytes, labeled as such; no freed-space promises.
- Out of Slice 4: Dev caches (Slice 7), Windows.old, Delivery
  Optimization, WER, and Prefetch (removed from the Slice 4
  catalog/wire enum after Gemini review).

## Consequences
Restore History can roll back privacy traces only; deletion
transactions never offer file restoration. Real browser profiles,
background-mode detection, UAC per category, DISM duration/exit
codes, Recycle Bin across drives, and RTL/narrow-window visuals still
need manual verification on Windows.
