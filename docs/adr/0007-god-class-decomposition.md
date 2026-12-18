# ADR 0007 — God-class decomposition (deferred)

Status: Deferred to v3.0 (documented in PR #6, v2.3.0). Covers P2 #25.

## Context

`MainWindow.xaml.cs`, `Services/HardwareMonitorService.cs`, and
`Services/CleanupService.cs` are each thousands of lines mixing UI,
telemetry, registry, cleanup, and process management. Phase 2
(v2.3.0) deliberately extracted only the minimal pure seams needed to
test each fix (process identity, cleanup allowlist, IPC validation,
accuracy functions) instead of rewriting these classes while also
changing safety-critical behavior.

## Decision (deferred)

- In v3.0, decompose along the seams already proven by tests:
  telemetry collection vs. presentation, startup management, drive
  optimization, cache cleanup targets, and elevated-helper commands
  each become focused services behind small interfaces.
- Move one seam at a time with the existing test suite as the
  regression net; no big-bang rewrite.
- New behavior in v2.3.0 must land behind a pure/testable seam where
  practical, so the decomposition has more proven boundaries to cut
  along.

## Consequences

v2.3.0 keeps the large classes but every P0/P1/P2 fix in scope is
covered by tests at its seam. The decomposition is a v3.0 project,
not a drive-by refactor mixed into safety fixes.
