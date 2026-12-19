# ADR 0013 — Safe Services, Debloater & Profiles (Slice 6)

Date: 2026-12-19. Status: implemented on
`feat/services-debloater-profiles`, pending advisor code review
before merge into `v3/dev`.

## Decision

Independent modules under `Services/Optimization/Services/`,
`Services/Optimization/Debloat/`, and
`Services/Optimization/Profiles/`, with one ViewModel/View in the
Optimize tab. Exactly one new elevated batch action,
`services.startup-type.set`, approved by the user 2026-12-19; the
production registry is now 8 actions. The debloater runs in the
user context with no new action and no UAC.

## Services

- Closed catalog of 12: 7 core (DiagTrack, dmwappushservice,
  MapsBroker, RetailDemo, RemoteRegistry, Fax, WerSvc) and 5
  conditional (SysMain, XblGameSave, XboxGipSvc, XboxNetApiSvc,
  Spooler). WSearch stays out; no per-user templates; nothing on
  the hardcoded red-list is in the catalog (tested).
- Apply writes Manual only — never Disabled, never stops a
  running service; the preview says the change takes effect after
  restart and warns about running dependents. Restore writes only
  the recorded original from {automatic, automatic-delayed,
  manual, disabled}; Boot/System can never be written and classify
  as Unknown/not selectable. Delayed-auto is captured and restored
  via `ChangeServiceConfig2` (SERVICE_CONFIG_DELAYED_AUTO_START_INFO).
- AlreadyManual and NotInstalled are no-ops: they never enter the
  preview, a transaction, or a batch.
- SysMain is locked NotEligible unless the system drive is proven
  SSD/NVMe (MSFT_PhysicalDisk MediaType 4/5) and RAM is at least
  16 GB; HDD or unknown fails closed. Xbox services carry a Game
  Pass warning and never enter the Gaming profile. Spooler carries
  a printing/Print-to-PDF warning and stays outside Balanced and
  Gaming.
- SCM access is advapi32 P/Invoke (no new NuGet). Reads use
  query-only access; writes happen in the elevated helper.
  `CaptureBefore` reads the live startup type, so optimistic
  concurrency rejects a step changed between preview and UAC.
  Grouped rollback from Restore History uses one batch / one UAC.

## Debloater

- Closed allowlist of 12 consumer Appx packages, current user
  only, never provisioned. Store, Edge/WebView2, framework,
  resource, system, and non-removable packages are ineligible by
  construction and by fresh-scan double verification immediately
  before removal, with absence verified after.
- Fixed PowerShell from System32
  (`WindowsPowerShell\v1.0\powershell.exe`, never PATH) with
  `-NoProfile -NonInteractive`, `ArgumentList` only, a fixed
  script constant, and the package name passed via environment
  variable — no string interpolation. Both output streams drain
  in parallel (Slice 4 DISM deadlock lesson).
- Removal is honestly irreversible: ledger entries are
  `IsReversible=false` with the package identity and Store
  reinstall path recorded; no restore point is wasted. Packages
  may return for a new user account, and the UI says so.

## Profiles

- Balanced = core services + safe privacy tweaks. Gaming =
  Balanced + visual effects + SysMain only when eligible (never
  Xbox, never Spooler). Max = Gaming + remaining privacy tweaks +
  eligible conditional services + debloat, warnings in the
  preview. Every item is deselectable; any selection change
  invalidates the preview; stale state at apply rejects.
- System items (services + system tweaks) apply as one
  transaction through one batch / one UAC with the restore point
  deferred to the helper; user items (user tweaks + debloat) as a
  second transaction. A refused UAC stops everything. Profile
  state is always read live, never stored as truth.

## Manual checks still owed (not claimed from Linux/CI)

Real SCM read/write and delayed-auto round-trip, dependent-service
warnings, SysMain eligibility on the actual drive, one-UAC mixed
profile apply, grouped rollback from Restore History, Appx
removal/reinstall and PowerShell behavior under AV, and visual WPF
Arabic RTL / English narrow-window checks on the user's device.
