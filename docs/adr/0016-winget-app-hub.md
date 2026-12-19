# ADR 0016 — WinGet App Hub (Slice 9)

## Decision
Curated catalog install by exact ID only (no free search);
upgrade/uninstall only for packages discovered from the
`winget` source with a valid ID. Every operation runs
`winget.exe` directly via `ArgumentList` with `--id <id>
--exact --source winget`; IDs must match a strict regex that
rejects shell metacharacters, spaces, and leading dashes.

## Consent and interactivity
Source/package agreements are accepted only after explicit
user consent; without it the executor blocks every operation
(and scan) before any process starts. Default is
`--silent --disable-interactivity`; interactive installers
are an explicit opt-in that drops both flags.

## Queue, admin, timeout
Operations run sequentially, one at a time — there is no
upgrade-all and no parallelism. The user selects exact
operations from a preview; selection changes invalidate it.
winget always runs unelevated (no runas, no Batch helper,
registry stays at 8 actions): an installer that needs admin
raises its own natural UAC prompt, and denial fails honestly.
Per-operation timeouts (15m install/upgrade, 5m uninstall)
and user cancel kill the winget process tree.

## Uninstall safety
Runtimes, VC++, WebView2, Defender, drivers, App Installer,
and Tempo itself are denylisted and can never be uninstalled
from the hub; they are also hidden from the installed list.
Uninstall requires a confirmation naming irreversibility and
possible app-data loss.

## Honest success
Spinner/progress output is ignored. Success requires the
exit result plus a post-operation `winget list` probe:
install present, upgrade at the available (or changed)
version, uninstall absent. Exit 0 with a failed post-check
is reported as failure. Reboot-required exits are surfaced,
never auto-rebooted. Each operation is ledgered in one
transaction as irreversible with before/after versions; no
restore point is wasted. Missing winget is a clean empty
state pointing at Microsoft Store App Installer; Tempo never
installs winget itself.
