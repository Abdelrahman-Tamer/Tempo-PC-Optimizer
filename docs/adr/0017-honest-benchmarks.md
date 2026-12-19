# ADR 0017 — Honest Benchmarks (Slice 10)

## Decision
Benchmarks are read-only, user-scope measurements with no
score and no estimated totals. Boot data comes from
structured Event 100/101 XML parsing (missing fields are
null, never 0; AccessDenied/NoEvents/Stale are explicit
states; no elevation is requested). Idle footprint uses a
fixed 10s protocol (warm-up excluded, median/min/max CPU,
committed bytes, process census split by session with an
explicit background definition, Tempo shown separately,
Clean/Noisy quality). Disk keeps logical cleaned bytes and
observed free-space delta as separate numbers forever.
Cold-launch timing is opt-in, refuses already-running apps,
labels cache state Unknown/LikelyWarm, and reports the
median of runs. No PresentMon/FPS in this slice.

Before/After comparison carries a comparability verdict
(Comparable/Caution/NotComparable with reasons: power
source/plan, noisy capture, uptime bucket, machine,
Fast Startup, same boot event, different exe, missing core
metric). Percent is shown only when the baseline is
positive; regressions are flagged as plainly as
improvements.

History lives in `%LocalAppData%\Tempo\benchmarks` with the
ledger pattern (atomic replace + .bak, SHA-256 envelope,
corrupt quarantine, retention 100, pinned snapshots never
auto-pruned) plus JSON export. Charts are native WPF
polylines with gaps for missing values, always beside the
exact numeric table.

## Consequences
No new BatchActionId; the production registry stays at 8.
The legacy elevated `--measure-boot` path is untouched here
and is retired in Slice 11. Manual checks still owed on a
real device: Event Log access, Fast Startup behaviour,
CPU/commit sanity vs Task Manager, launch timing on real
apps, and RTL chart/table layout in a narrow window.
