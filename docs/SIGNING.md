# Signing

See [CODE_SIGNING_POLICY.md](../CODE_SIGNING_POLICY.md). Current
builds are unsigned. The signed pipeline (Slice 12): GitHub Actions
builds app + helper, SignPath signs Tempo-owned binaries after
manual approval, Inno compiles from an explicit payload, the Setup
is signed, every signed PE is verified, SHA-256 hashes are computed
after signing, and a draft release is created for manual publish.
