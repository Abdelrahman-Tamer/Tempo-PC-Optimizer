# ADR 0015 — Gaming Mode, EcoQoS rules, power plan

Slice 8 adds a runtime Gaming Mode session and per-app
priority/EcoQoS rules keyed by exact exe path. Closed actions
only (QuietBackground, EcoOnly, BelowNormalOnly, Normal,
AboveNormalGame opt-in); never High/Realtime, affinity,
suspend, hooks/injection, or anti-cheat interference.
Foreground detection is an out-of-context WinEvent hook
(EVENT_SYSTEM_FOREGROUND, skip own process) with a 3s
fallback timer, only while auto-detect is enabled; session
ends on exact game-instance exit, not Alt-Tab.

The session journal (LocalAppData) is written before the
first mutation with exact-instance snapshots and power-plan
GUIDs, so stop, game exit, Tempo exit and crash recovery
restore the same state. Power switching uses only an
existing High Performance scheme on AC power; no scheme
creation, Ultimate Performance, or value edits, and a
mid-session user change is never overridden. Game Mode,
Game DVR and HAGS are read-only status plus Settings links.
Memory Trim is opt-in, once at start, exact-identity
re-verified. No new BatchActionId: registry stays 8, no UAC.

AppSleep apply is atomic (EcoQoS first, priority second,
rollback on failure) and EcoQoS state is tri-state; when
the original masks are unreadable, Wake returns control to
Windows (0,0) and the UI says so instead of claiming exact
restore. Gaming Mode does not guarantee FPS.
