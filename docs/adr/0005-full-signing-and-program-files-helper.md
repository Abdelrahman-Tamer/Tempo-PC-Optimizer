# ADR 0005 — Full Authenticode signing + elevated helper in Program Files (deferred)

Status: Deferred to v3.0 (documented in PR #6, v2.3.0). Covers P1 #5.

## Context

Tempo is currently unsigned, and the elevated helper is the same EXE
relaunched with `runas` from wherever the user installed/extracted it —
potentially a user-writable folder. An attacker who can replace the EXE
in that folder gets an elevated process when the user approves UAC.
PR #3 prepared the updater Authenticode gate (WarnOnly until signing is
active, ADR 0003) and PR #5/#6 tightened the helper's argument surface
and IPC channel, but neither closes this hole: the binary itself is not
yet signed and does not live in a protected location.

## Decision (deferred)

- Sign release binaries with Authenticode (SignPath or equivalent) and
  flip the updater gate from WarnOnly to Enforce once signed releases
  are the norm (condition in ADR 0003).
- Install the elevated helper (or the whole app) under Program Files
  with an ACL that standard users cannot modify, so the elevated image
  cannot be swapped by a non-admin process.
- Verify the helper image's signature/publisher before relaunching it
  elevated, using the same strict WinVerifyTrust policy as the dotnet
  resolution in PR #6 (cache-only revocation, exact publisher, Code
  Signing EKU).

## Consequences

Until v3.0 this remains a documented, accepted risk: UAC approval is
the user's trust decision, and the helper accepts only the narrow,
validated command set from ADR 0004. No code in v2.3.0 pretends the
app is signed; README/docs state the unsigned status honestly.
