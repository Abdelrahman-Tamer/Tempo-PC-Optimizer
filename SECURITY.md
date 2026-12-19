# Security

Report vulnerabilities privately via GitHub Security Advisories on
this repository. Please do not open public issues for exploitable
bugs.

Design commitments: closed elevated action allowlist (8 actions),
preview-as-contract before system changes, write-ahead transaction
ledger with rollback, hardcoded red-list of critical services,
fail-closed helper verification, and an updater that pins the exact
asset, allowlists download hosts on every redirect, re-hashes
before launch, and in signed builds enforces the exact publisher.
