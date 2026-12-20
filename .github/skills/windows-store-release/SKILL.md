---
name: windows-store-release
description: Release the current official Windows build to the Microsoft Store when the user explicitly requests a Store release.
---

# Windows Store release

When the user explicitly requests a Store release:

1. Verify the intended merged commit is on `main` and its official **Windows
   build** workflow run completed successfully. Find and inspect the run:

   ```powershell
   gh run list --workflow windows.yml --branch main --event push --limit 10
   gh run view <build-run-id>
   ```

   Confirm it is a completed successful `push` for the intended commit. Do not
   treat a PR build or a different main run as the release build.
2. Dispatch the Store workflow directly as `release-latest` on `main`. For
   GitHub CLI:

   ```powershell
   gh workflow run store-release.yml --ref main `
     -f stage=release-latest `
     -f confirm_store=9P1153MP6R32
   ```

   The workflow requires that exact Store confirmation. Leave the optional
   `approved_base_price_id` unset; do not authorize or infer a price change.
   The workflow resolves and validates the latest official release itself.
3. Rely on the workflow's built-in provenance, package, draft, status, pricing,
   and submission guards. Do not run separate preflight/status/inspect-draft
   workflows, impose extra human or package-testing gates, or ask for another
   confirmation unless the user requests it or the workflow actually fails.
4. Verify the exact dispatched run. Report workflow success, certification
   request acceptance, certification, and publication as distinct states:
   a green run or accepted submission is not proof that certification passed
   or the Store listing is published. State only what the run or later status
   evidence confirms.
5. If it fails, inspect that exact run and resolve the reported error. Never
   retry an uncertain submission or bypass a workflow guard.

Do not dispatch without the user's release request, claim success without
evidence, or interrupt an active cast. See the [release workflow
guide](../../../docs/store/pipeline.md) for workflow behavior and safeguards.
