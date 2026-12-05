# Build validation

- Use the host-native architecture for local app builds. On an ARM64 Windows host, use `-p:Platform=ARM64 -r win-arm64`; do not default to `win-x64`.
- Leave x64 compatibility builds to CI unless explicitly requested or needed to validate an x64-specific change.
- Run only the builds and tests needed for the change; do not produce additional architecture builds without a concrete validation need.

# Pre-push privacy review

- Before every assistant-initiated push, review the exact outgoing commits, commit metadata, changed public files, and intended artifacts, not just the dirty worktree or final diff.
- Check for accidental personal or sensitive data, including user-home paths, usernames, machine/device/network identifiers, private logs or receipts, contact details, and credentials. Use portable placeholders or redact unintended data; keep findings redacted in public reports and PR text.
- Preserve intentional public commit authorship and required license attribution. Ask when intent is uncertain, and do not push unresolved findings. Rewriting published history requires separate authorization.
- Existing scanners may supplement this review but are not proof of absence. This is an assistant workflow gate, not a guarantee against every disclosure or enforcement of manual pushes; do not install tools or alter hooks/global Git settings just to implement it.
