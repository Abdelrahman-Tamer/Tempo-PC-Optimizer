# ADR 0019 — SignPath, Program Files helper, installer hardening

Status: accepted (Slice 12), signing activation pending SignPath.

- Separate `Tempo.ElevatedHelper.exe` (BCL + `Tempo.Elevation.Core`
  linked sources; no WPF/sensors) is the only elevated image.
  Tempo.exe rejects elevated commands.
- Helper trusted only from Program Files: canonical path, no
  reparse component, directory/file not user-writable. Signed
  builds (`-p:TempoEnforceSigning=true`) also require
  WinVerifyTrust, exact publisher `SignPath Foundation`, Code
  Signing EKU and version match. Any failure refuses before UAC.
- Portable copies ship without the helper; admin actions are
  refused honestly, user-scope features keep working. Debug builds
  may use a sibling helper; Release never does.
- Updater: exact publisher match only (substring removed); signed
  builds compile in Enforce and ignore user-writable settings.
- Installer: explicit payload list (no wildcard/recursive copy),
  `SignedUninstaller` behind `SIGNING_ENABLED`, known-file deletion
  with reparse refusal instead of recursive tree deletion.
- Upstream DLLs are never re-signed. Release is manual
  `workflow_dispatch` producing a draft behind an environment
  approval; no tag/push auto-publish. Batch registry stays 8.
