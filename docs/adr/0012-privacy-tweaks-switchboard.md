# ADR 0012 — Privacy & Tweaks Switchboard (Slice 5)

Date: 2026-12-19. Status: implemented on `feat/privacy-tweaks`,
pending advisor code review before merge into `v3/dev`.

## Decision

Eight closed, honest tweaks in an independent
`Services/Optimization/Privacy/` module. Three system tweaks
(telemetry required-only, Delivery Optimization no-peering,
activity-history publish/upload off) run through exactly one new
elevated batch action, `privacy.system-tweak.set`, approved by the
user 2026-12-19; the production registry is now 7 actions. Five
user tweaks (advertising ID, tailored experiences, app-launch
tracking, background Store/UWP apps, reduced visual effects) run
directly in a write-ahead transaction with no UAC.

## Boundaries

- The batch plan carries only `{tweakId, mode, desiredState}`.
  Registry paths, value names, and kinds are hardcoded in the
  catalog inside the helper; there is no free path, name, or kind.
- Apply values are fixed by the catalog (AllowTelemetry=1, never 0;
  DODownloadMode=0; Publish/UploadUserActivities=0). Restore writes
  only Missing (delete) or a documented in-range original
  (telemetry 0–3, delivery 0/1/2/3/99/100, activity 0/1), validated
  in the handler before execution.
- `CaptureBefore` reads the live snapshot, so optimistic
  concurrency rejects a step whose state changed between preview
  and UAC instead of overwriting it.
- External policy is read-only. A system policy value Tempo did not
  write (proven via the transaction ledger) classifies as
  ManagedByPolicy and is never overwritten; Tempo's own applied
  values classify as Applied and roll back normally, grouped into
  one UAC from Restore History. HKLM/HKCU policy overrides for the
  user tweaks (advertising ID, tailored experiences, app-launch
  tracking, background apps) also classify as ManagedByPolicy,
  because an HKCU write under policy would be a placebo.
  LetAppsRunInBackground=0 means "user in control" and does not
  manage.
- Zero placebo: telemetry Required data still flows; Windows
  Update still downloads from Microsoft; activity history is not
  erased locally; background apps means Store/UWP only, never
  Win32, with a sign-out notice; visual effects preserve font
  smoothing and thumbnails and never write VisualFXSetting or
  UserPreferencesMask. No Defender, SmartScreen, Windows Update,
  Pagefile, TCP/IP, services (Slice 6), Copilot/Widgets/Recall/
  Bing, and no Registry Cleaner.
- Mixed system+user selection applies as two transactions, system
  first; a refused UAC stops everything. The preview states this
  honestly. Selection changes invalidate the preview, and applying
  a stale preview is rejected.
- Rollback restores bytes and registry kinds exactly, including a
  Custom original and Missing (delete). Visual-effects apply and
  rollback broadcast WM_SETTINGCHANGE best-effort; Explorer is
  never killed and the UI says sign-out/Explorer restart may be
  needed.
- RestoreHistoryViewModel no longer uses ConfigureAwait(false) on
  UI-touching awaits (Slice 3 crash class), guarded by a source
  test.

## Consequences

Windows may show "Managed by your organization" after a system
tweak; the confirmation text says so before applying. Real-device
checks still owed: policy appearance in Settings, UWP notification
delay, Win11 background-settings section, sign-out effects, visual
RTL/narrow-window check, and a real grouped rollback with one UAC.
