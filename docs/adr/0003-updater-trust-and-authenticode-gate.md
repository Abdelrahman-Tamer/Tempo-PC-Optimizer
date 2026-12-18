# ADR 0003 — Updater Trust Model and Authenticode Gate

**Status:** Accepted (PR #3, v2.3.0 hardening)
**Covers:** P0 #4 (circular update trust), P1 #17 (stale binaries and signing claims), P2 #23 (check failure shown as "up to date")

## Context

The updater downloaded an installer and verified its SHA-256 against a
hash published in the same GitHub release body as the binary. That is
circular trust: anyone who can replace the release asset can also
replace the hash. Additional gaps:

- Any `.exe` asset in the release was accepted (first match), with a
  fallback URL guessing `Tempo-Setup.exe`.
- The download URL host was not checked, and redirects were followed
  blindly.
- A version less than or equal to the running build could be offered.
- The installer landed in a predictable shared temp directory and was
  hashed once after download, leaving a swap window before the UAC
  elevation prompt.
- A failed update check (network/parse) returned `null`, which the UI
  displayed as "You are already using the latest version", and the
  cache timestamp was written before parsing, suppressing retries.
- `docs/` (the published site) shipped a stale `Tempo-Setup.exe` and
  `Tempo-v2.2.4-win-x64.zip`, linked a non-existent
  `Tempo-v2.2.8-win-x64.zip`, and claimed "Free code signing provided
  by SignPath" while builds are in fact unsigned.

Live release verification (2026-12-19, GitHub API): latest release is
`v2.2.8` with assets `Tempo-Setup-v2.2.8.exe` and
`Tempo-v2.2.8-win-x64.zip`. The pinned asset name is therefore
`Tempo-Setup-v<version>.exe`, derived from the release tag — not the
unversioned name guessed in the Phase 2 plan.

## Decision

1. **Pin the asset.** Only the exact asset `Tempo-Setup-v<tag>.exe`
   for the release version is accepted. No fallback URL. The SHA-256
   is extracted from that asset's own line in the release body.
2. **Allowlist hosts.** Download and API URLs must be HTTPS on
   `github.com` / `objects.githubusercontent.com` /
   `release-assets.githubusercontent.com` (plus `api.github.com` for
   the API call). Redirects are followed manually
   (max 5 hops) and every hop's host is checked, because GitHub
   redirects asset downloads to `objects.githubusercontent.com`.
3. **Newer only.** A release whose version is `<=` the running build
   is reported as up-to-date and never offered for download.
4. **Restricted staging + re-hash.** The installer downloads into a
   per-update directory under `%LOCALAPPDATA%\Tempo\Updates` (not
   shared `%TEMP%`), with reparse-point checks on every path component
   and a protected DACL granting access to the current user,
   Administrators, and SYSTEM only (creation fails closed). The file
   is hashed after download and **re-hashed immediately before the
   elevated launch**, closing the swap window between verification
   and UAC.
5. **Authenticode gate, WarnOnly by default.** A real publisher check
   (WinVerifyTrust + signer certificate name) runs before launch,
   behind `UpdateSettings.AuthenticodeGate` (`WarnOnly` default /
   `Enforce`) and `ExpectedPublisher`. In `WarnOnly` the current
   unsigned update path keeps working and the missing/invalid
   signature is a warning. **Flip condition:** set `Enforce` with the
   real publisher name only after SignPath (or equivalent) signing is
   active and a signed release has been verified end-to-end; flipping
   earlier would break updates for every existing user. The gate
   decision itself is a pure function, unit-tested without needing a
   signed binary on the CI runner.
6. **Honest check results.** `CheckForUpdatesAsync` returns a distinct
   `UpToDate` / `UpdateAvailable` / `CheckFailed` result. The UI shows
   check failures as failures. The cache timestamp is written only
   after a successful parse and validation.
7. **Repo hygiene.** Stale binaries are deleted from `docs/` and a
   regression test bans `*.exe`/`*.zip` there. Site/README download
   links point at the real GitHub Release assets. Signing claims now
   state builds are unsigned with signing planned. `SHA256SUMS.txt`
   is kept, corrected to the real published asset names (its hashes
   already matched the v2.2.8 release digests); it is a convenience
   copy — the release notes remain the source users verify against.

## Consequences

- A compromised release can no longer substitute a differently named
  binary or redirect the download off GitHub, and a swapped staged file is caught before elevation. Residual risk remains until
  signing is enforced: a fully compromised GitHub release (asset +
  body hash together, correct pinned name) would still pass — that is
  exactly what the `Enforce` flip closes, and why it must happen as
  soon as signing is live.
- If a future release renames the installer asset, the updater will
  honestly report `CheckFailed` instead of guessing; renaming the
  asset requires updating `ExpectedAssetName` in the same release.
- Rollback is a plain revert; deleting the `docs/` binaries is the
  only hard-to-reverse part (they remain in Git history and were
  stale).
