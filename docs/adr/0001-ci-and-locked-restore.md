# ADR 0001: CI on windows-latest with locked restore

## Status

Accepted

## Date

2026-12-19

## Context

Tempo is a `net10.0-windows` WPF + Windows Forms utility. It can only be
built and tested on Windows, yet the repository had no CI at all: no
`.github/workflows`, no solution file, no SDK pin, and no NuGet lockfile, so
transitive dependencies were not reproducible between machines. One existing
test, `ScreenshotCaptureTests.GenerateFreshShowcaseScreenshots`, renders the
real WPF window and writes showcase images into `docs/assets` as a side
effect, which must never happen in CI.

This is PR #1 of the approved v2.3.0 roadmap (Phase 1 audit, CI/CD status):
every subsequent PR must be verified automatically on real Windows before
merge.

## Decision

1. **CI platform:** GitHub Actions on `windows-latest`, triggered on `push`
   to `main` and on `pull_request` targeting `main`
   (`.github/workflows/ci.yml`). Steps: checkout, `actions/setup-dotnet`,
   `dotnet restore Tempo.sln --locked-mode`,
   `dotnet build Tempo.sln -c Release --no-restore`, and
   `dotnet test Tempo.Tests/Tempo.Tests.csproj -c Release --no-build --filter "Category!=LocalUI&Category!=HostEnvironment"`.
2. **Solution file:** `Tempo.sln` contains `Tempo.csproj` and
   `Tempo.Tests/Tempo.Tests.csproj` so one restore/build covers both.
3. **SDK pin:** `global.json` pins SDK `10.0.100` with
   `rollForward: latestFeature` and `allowPrerelease: false`. This locks the
   major version to .NET 10 while allowing newer feature bands on the
   runner, so CI does not break every time GitHub updates the runner SDK.
   `latestPatch` was rejected as too narrow and breakage-prone.
4. **Locked restore:** `RestorePackagesWithLockFile=true` in both projects;
   `packages.lock.json` (root and `Tempo.Tests/`) is committed, and CI
   restores with `--locked-mode`, which fails if the lockfile does not match
   the project files. Dependency changes must therefore commit the updated
   lockfile in the same PR.
5. **LocalUI trait isolation:** `ScreenshotCaptureTests` is tagged
   `[Trait("Category", "LocalUI")]` and excluded in CI. It stays runnable
   locally with `dotnet test --filter "Category=LocalUI"`. CI must modify
   zero files in `docs/assets`.
6. **HostEnvironment trait isolation:** two pre-existing tests in
   `Tempo.Tests/UiAndReleaseTests.cs` assert facts about the physical host
   rather than product logic, so they are tagged
   `[Trait("Category", "HostEnvironment")]` and excluded in CI (assertions
   unchanged, never deleted or weakened):
   - `HardwareMonitor_GetStorageMetricsWithDriveType_ResolvesReadyDrives`
     asserts the C: drive's media type resolves as `SSD` via
     `MSFT_PhysicalDisk` WMI. A GitHub-hosted VM's virtual disk reports an
     unspecified media type, which the product correctly surfaces as
     `Unknown`.
   - `HardwareMonitor_GetStartupAppsAndBootPerformance_DoesNotThrow`
     asserts non-empty registry startup entries and non-null BIOS boot
     time / last-boot data. A GitHub-hosted VM guarantees neither; the
     product's null fallback for missing firmware data is by design.
   Evidence: CI run #2 (commit `fa7843f`) — locked restore and Release
   build green, tests 58/60 passed with exactly these two failing for the
   host reasons above. Local full test runs still include them
   (`dotnet test` with no filter, or
   `--filter "Category=HostEnvironment"` to run just these two); they are
   the maintainer's real-hardware check.
7. **Lockfile bootstrap:** the lockfiles must be generated on Windows for
   this `net10.0-windows` WPF solution, and `workflow_dispatch` is not
   available for a workflow that does not yet exist on `main`. So the first
   version of `ci.yml` in this PR carries temporary bootstrap steps: on
   `push`/`pull_request`, if `packages.lock.json` is missing, the job runs
   `dotnet restore` on `windows-latest`, commits the generated lockfiles
   back to the branch (`[skip ci]`, `contents: write` for that job only),
   and then still runs the locked restore, build, and tests in the same
   run. Once the lockfiles are committed and `--locked-mode` is green, a
   follow-up commit in this same PR removes the bootstrap steps and the
   write permission, leaving a clean read-only CI.
8. **Culture/language-deterministic tests:** CI run #3 (head `0bf4972`)
   passed locked restore and Release build but failed one test
   (57/58): `StartupAppItem_SystemManagedStatusLabels` expected the
   English label `"System"` and got the Arabic `"نظام (محمي)"`. Root
   cause: `StartupAppItem.StatusLabel` localizes via the process-wide
   static `LocalizationManager.CurrentLanguage`;
   `UiAndReleaseTests` switches it to `"ar"` and never restored it,
   and xUnit runs test classes in parallel, so the label test
   intermittently observed Arabic (it had passed in run #2). Fix,
   test-only: both classes share a non-parallel
   `[Collection("LocalizationState")]`, the label test pins `"en"`
   explicitly and restores the previous language in `finally`
   (asserting the exact `"System (Protected)"`), and the
   language-switching test restores `"en"` when done. No product
   behavior changed and no assertion weakened.

## Alternatives Considered

### Generate lockfiles on a Linux machine / by hand

- Pros: no temporary bootstrap steps in the workflow.
- Cons: restore for `net10.0-windows` WPF (Windows targeting packs,
  runtime-specific assets) is not trustworthy off Windows; a wrong lockfile
  would fail `--locked-mode` or, worse, silently pin the wrong graph.
- Rejected: the lockfile must come from the same platform CI verifies on.

### workflow_dispatch generator job

- Pros: explicit, manually triggered generation.
- Cons: GitHub does not expose `workflow_dispatch` until the workflow file
  exists on the default branch, so it cannot bootstrap its own first PR.
- Rejected: replaced by the automatic missing-lockfile check above.

### Upload lockfiles as a workflow artifact and commit them manually

- Pros: workflow never needs `contents: write`.
- Cons: artifact download adds a manual round-trip and the PR cannot go
  green in one flow.
- Rejected: the auto-commit is temporary, branch-scoped, and removed in
  this PR; final CI is read-only.

### Skip lockfiles (plain restore in CI)

- Pros: simpler workflow.
- Cons: transitive NuGet versions float between runs and machines; the
  audit flagged exactly this reproducibility gap.
- Rejected: locked restore is the point of this PR.

## Consequences

- Every PR to `main` is built and tested on real Windows before merge;
  local Linux/macOS checks are never claimed as Windows verification.
- Changing a `PackageReference` requires committing the regenerated
  `packages.lock.json` files, or CI restore fails with a clear error.
- The screenshot showcase test no longer runs in CI; regenerating
  `docs/assets` images is an explicit local action
  (`dotnet test --filter "Category=LocalUI"`).
- The two `HostEnvironment` tests no longer run in CI; they remain part of
  local full runs on real hardware, where their host assertions are
  meaningful. CI therefore verifies 58 of 60 tests; the excluded two are
  documented above, not silently dropped.
- Runner SDK feature-band updates are absorbed by `latestFeature`; a
  future .NET major upgrade is a deliberate `global.json` change.
- Rollback: revert this PR. No production code or behavior changes; the
  `LocalUI` trait alone is harmless if left behind.
