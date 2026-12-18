# ADR 0006 — Feedback backend proxy (deferred)

Status: Deferred to v3.0 (documented in PR #6, v2.3.0). Covers P1 #18.

## Context

In-app feedback currently goes through the user's own mail client /
direct channels. A first-class feedback feature needs a backend
endpoint, and shipping a client-embedded API key or an unauthenticated
endpoint would invite spam and abuse (no rate limiting, no captcha,
key extraction from the binary).

## Decision (deferred)

- Stand up a small backend proxy that holds any provider credentials
  server-side; the client ships no secrets.
- The proxy enforces rate limiting per IP/install, payload size caps,
  and a captcha or proof-of-work challenge before accepting feedback.
- The client treats feedback submission as best-effort: failure is
  reported honestly and never blocks or fakes success.

## Consequences

No feedback backend is added in v2.3.0. The existing mail-client flow
stays, and no credential is embedded in the client.
