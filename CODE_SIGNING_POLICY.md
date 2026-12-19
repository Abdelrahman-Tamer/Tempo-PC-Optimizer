# Code Signing Policy

Tempo PC Optimizer is open source under the MIT license. Current
public builds are **unsigned** until a signing provider accepts the
project; nothing in this repository claims otherwise.

When signing is active through SignPath Foundation, releases will
state: "Free code signing provided by SignPath.io, certificate by
SignPath Foundation", and the Windows publisher will be
**SignPath Foundation**, not the author personally.

- Roles: Abdelrahman Emam is Author, Reviewer and Approver. Every
  signing request is manually approved; no automatic signing.
- Only Tempo-owned binaries are signed: `Tempo.exe`,
  `Tempo.ElevatedHelper.exe`, `Tempo.Elevation.Core.dll` and the
  Setup installer. Third-party DLLs are never re-signed as Tempo's
  (see THIRD_PARTY_NOTICES.md).
- Builds submitted for signing come only from GitHub Actions
  artifacts of this repository, behind a manual release dispatch.
- The elevated helper runs only from a Program Files install after
  fail-closed verification (path, reparse, ACL, and in signed
  builds WinVerifyTrust + exact publisher + Code Signing EKU +
  version match). Portable copies cannot elevate.
