---
applyTo: "eng/pipelines/**/*.yml"
---
# Azure DevOps CI/CD Pipeline Guidelines

## Purpose

Rules and conventions for editing the Azure DevOps CI/CD pipelines that build, test, and validate Microsoft.Data.SqlClient. These pipelines live under `eng/pipelines/` (excluding `onebranch/`, which is covered by separate instructions).

**ADO Organization**: sqlclientdrivers | **ADO Project**: ADO.NET

## Pipeline Layout

Two categories of pipelines exist in this repository:

- **CI/PR pipelines** (`eng/pipelines/`) — Build, test, and validate on every push/PR
- **OneBranch pipelines** (`eng/pipelines/onebranch/`) — Official signing/release builds (separate instructions file)

Top-level CI pipeline files:
- `dotnet-sqlclient-ci-core.yml` — Reusable core template; CI pipelines extend this
- `dotnet-sqlclient-ci-package-reference-pipeline.yml` — CI with Package references (Release)
- `dotnet-sqlclient-ci-project-reference-pipeline.yml` — CI with Project references (Release)
- `ci/stress/sqlclient-ci-stress-pipeline.yml` — Stress test pipeline and templates
- `pr/sqlclient-pr-pipeline.yml` - PR validation

Reusable templates are organized under:
- `common/templates/jobs/` — Job templates (`ci-build-nugets-job`, `ci-code-coverage-job`, `ci-run-tests-job`)
- `common/templates/stages/` — Stage templates (`ci-run-tests-stage`)
- `common/templates/steps/` — Step templates (build, test, config, publish)
- `jobs/` — Package-specific CI jobs (pack/test Abstractions, Azure, Logging, stress)
- `stages/` — Package-specific CI stages (generate secrets, build SqlServer/Logging/Abstractions/SqlClient/Azure, verify packages)
- `libraries/` — Shared variables (`ci-build-variables.yml`)
- `steps/` — SDK install steps

## CI Core Template

`dotnet-sqlclient-ci-core.yml` is the central orchestrator for the Package/Project reference CI pipelines.

Key parameters:
- `referenceType` (required) — `Package` or `Project`; controls how sibling packages are referenced
- `buildConfiguration` (required) — `Debug` or `Release`
- `testJobTimeout` (required) — test job timeout in minutes
- `targetFrameworks` — Windows test TFMs; default `[net462, net8.0, net9.0, net10.0]`
- `targetFrameworksUnix` — Unix test TFMs; default `[net8.0, net9.0, net10.0]`
- `netcoreVersionTestUtils` — default runtime for shared test utilities; default `net10.0`
- `testSets` — test partitions; default `[1, 2, 3]`
- `useManagedSNI` — SNI variants to test; default `[false, true]`
- `runAlwaysEncryptedTests` — include AE test set; default `true`
- `runMacOSTests` — include macOS driver and extension tests; default `true` for CI, disabled by both project/package PR pipelines
- `runLegacySqlTests` — include SQL Server 2016/2017 manual-test legs; default `true`
- `debug` — enable debug output; default `false`
- `dotnetVerbosity` — build verbosity; default `normal`

## Build Stage Order

Stages execute in dependency order (Package reference mode requires artifacts from prior stages):
1. `generate_secrets` — Generate test secrets
2. `build_sqlserver_package_stage` — Build `Microsoft.SqlServer.Server`
3. `build_logging_package_stage` — Build Logging package
4. `build_abstractions_package_stage` — Build Abstractions (package mode depends on Logging)
5. `build_sqlclient_package_stage` — Build SqlClient and produce the AKV provider package
6. `build_azure_package_stage` — Build Azure extensions
7. `verify_nuget_packages_stage` — Verify NuGet package metadata
8. `ci_run_tests_stage` — Run MDS and AKV test suites

Stress testing is no longer a stage threaded through `dotnet-sqlclient-ci-core.yml`; it lives under `eng/pipelines/ci/stress/` as a separate pipeline flow.

When adding a new build stage, respect the dependency graph and pass artifact names/versions to downstream stages.

## PR vs CI Pipeline Differences

PR pipelines:
- Run tests on Windows and Linux only; macOS driver and extension coverage remains in CI
- Trigger on PRs targeting `release/7.1`; path filters vary by pipeline
- Exception: the legacy `sqlclient-pr-package-ref-pipeline.yml` has an empty branch include list, so it has no PR trigger and is manual-queue only
- Use reduced TFM matrix: `[net462, net8.0, net9.0]` (excludes net10.0)
- Timeout: 90 minutes
- Package-ref PR disables Always Encrypted tests in Debug config and also disables legacy SQL Server test legs to keep validation fast

CI pipelines:
- Trigger on push to `release/7.1` (GitHub) and `internal/release/7.1` (ADO) with `batch: true`
- Exception: the legacy `dotnet-sqlclient-ci-package-reference-pipeline.yml` has its GitHub `release/7.1` push entry commented out, so only the ADO push trigger is active; its GitHub daily schedule still runs
- Scheduled daily builds are staggered to avoid main and other release-branch schedules (see individual pipeline files for cron times)
- Full TFM matrix including net10.0 test legs and legacy SQL Server manual-test coverage

## Test Configuration

Test partitioning:
- Tests split into `TestSet=1`, `TestSet=2`, `TestSet=3` for parallelization
- `TestSet=AE` — Always Encrypted tests (controlled by `runAlwaysEncryptedTests`)

Test filters — default excludes `failing` and `flaky` categories:
- `failing` — known failures or platform-ineligible tests, always excluded from CI
- `flaky` — intermittent failures, quarantined in separate pipeline steps
- `nonnetfxtests` / `nonnetcoreapptests` — platform-specific exclusions
- `nonwindowstests` / `nonlinuxtests` — OS-specific exclusions

Flaky test quarantine:
- Quarantined tests (`[Trait("category", "flaky")]`) run in separate steps after main tests
- Quarantine filters use `category=flaky&category!=failing`
- Main test runs are not blocked by flaky failures
- No code coverage collected for flaky runs
- Configured in `common/templates/steps/build-and-run-tests-netcore-step.yml`, `build-and-run-tests-netfx-step.yml`, and `run-all-tests-step.yml`

### Platform-specific exclusions depend on runner filters

The `Microsoft.DotNet.XUnitExtensions` version used by this repository implements
`[PlatformSpecific]` as a trait-based exclusion, **not an automatic skip**. During
discovery, its discoverer adds `category=failing` on a nonmatching platform. On a
matching platform, it adds no `failing` trait of its own. The runner must exclude
`failing`; the attribute alone does not prevent execution.

Categories are additive. For example, a Windows-only test also marked
`[Trait("category", "flaky")]` has `flaky` on Windows, but both `flaky` and `failing`
on Linux/macOS. A filter of `category=flaky` still selects it on Linux/macOS.
The resulting failure can be an unsupported API, such as distributed transaction
promotion throwing `PlatformNotSupportedException`, rather than a product regression.

Keep platform exclusions in **every regular and quarantine CI filter**:

- Regular: `category!=failing&category!=flaky&category!=interactive`
- Quarantine: `category=flaky&category!=failing`

An explicit `TestFilters` or `--filter` replaces the default category exclusions;
it does not extend them. A `TestSet` restriction or unsigned-test exclusion does
not restore the missing platform guard. Do not assume that excluding `flaky` in
regular runs also protects quarantine runs. Filtered-out tests are not executed
or reported as skipped.

### SNI and test timeouts

SNI testing — `useManagedSNI` controls testing with native SNI (`false`) or managed SNI (`true`)

Test timeout — `--blame-hang-timeout 10m` (configured in `build.proj` and threaded through CI test steps); tests exceeding 10 minutes are killed

## Variables

- All CI build variables centralized in `libraries/ci-build-variables.yml`
- Package versions use `-ci` suffix (e.g., `7.0.0.$(Build.BuildNumber)-ci`)
- `assemblyBuildNumber` derived from first segment of `Build.BuildNumber` (16-bit safe)
- `localFeedPath` = `$(Build.SourcesDirectory)/packages` — local NuGet feed for inter-package deps
- `packagePath` = `$(Build.SourcesDirectory)/output` — NuGet pack output

## Variable Naming — Avoid `{COMMAND}ARGUMENTS` Names

The dotnet CLI (via System.CommandLine) reads environment variables named `{COMMAND}ARGUMENTS` and silently injects their content into the parsed arguments for that subcommand. Because Azure DevOps automatically exposes all pipeline variables as uppercased environment variables, a pipeline variable named `runArguments` becomes `RUNARGUMENTS`, which `dotnet run` reads and injects into the application's `args[]` — bypassing the `--` separator.

**Forbidden variable names** (any casing):
- `runArguments` — injected into `dotnet run`
- `buildArguments` — injected into `dotnet build`
- `testArguments` — injected into `dotnet test`
- Any name matching `{dotnet-subcommand}Arguments`

**Use instead**: `dotnetBuildOpts`, `dotnetRunOpts`, `stressTestArgs`, or other names that do not match the `{COMMAND}ARGUMENTS` pattern.

This affects ALL .NET SDK versions (8.0+). The injection is invisible in `[command]` log lines, making it extremely hard to diagnose. The only symptom is the application receiving unexpected arguments.

## Conventions When Editing Pipelines

- Always use templates for reusable logic — do not inline complex steps
- Pass parameters explicitly; avoid relying on global variables
- Use descriptive stage/job/step display names
- When adding parameters, define them in the core template and thread through calling pipelines
- When adding test categories, update filter expressions in test step templates
- PR pipelines should run a minimal matrix for fast feedback
- Test changes via PR pipeline first — validation runs automatically
- Enable `debug: true` and `dotnetVerbosity: diagnostic` for troubleshooting
- Never commit credentials or secrets in pipeline files
- Signing and release are handled by OneBranch pipelines — not these CI/PR pipelines
