# Privacy

Tempo has no telemetry, analytics or tracking, and collects nothing
automatically.

Outbound network activity, all user-initiated or user-visible:

- **Update check**: queries the GitHub Releases API for this
  repository when the user checks for updates.
- **Optional feedback form**: sends only what the user types, plus
  hardware diagnostics (CPU/RAM percentages) only when the visible
  opt-in checkbox is selected. Nothing is sent without pressing
  send.
- **WinGet App Hub**: runs the local `winget` tool against the
  `winget` source when the user installs/updates/uninstalls apps.

Optimization history, transaction ledgers and benchmarks stay on
the device under `%LocalAppData%\Tempo`.
