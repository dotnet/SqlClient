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
- `targetFrameworks` — Windows test TFMs; default `[net462, net10.0]`
- `targetFrameworksUnix` — Unix test TFMs; default `[net10.0]`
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
- Trigger on PRs to `dev/*`, `feat/*`, `main`; exclude `eng/pipelines/onebranch/*` paths
- Use `[net462, net10.0]` on Windows and `[net10.0]` on Unix
- Timeout: 90 minutes
- Package-ref PR disables Always Encrypted tests in Debug config and also disables legacy SQL Server test legs to keep validation fast

CI pipelines:
- Trigger on push to `main` (GitHub) and `internal/main` (ADO) with `batch: true`
- Scheduled weekday builds (see individual pipeline files for cron times)
- Same supported TFM matrix as PR validation, with legacy SQL Server manual-test coverage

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
- Unified PR jobs also run quarantine steps, with separate TRX output and no coverage.

### Consistent test failure gate

The unified PR pipeline and both CI reference modes end with the shared
`common/templates/stages/test-failure-gate-stage.yml` stage. It reads all published test
results for the current build through `scripts/Test-FailureGate.ps1` using the job token.
The build-service identity must have permission to read test runs and results.

A case with at least one failure and no passes fails the gate, including quarantined cases
and cases executed only once. Results are combined across the entire matrix and all published
job attempts; any pass for the same case prevents this gate from failing it. Assemblies,
fully qualified names, and theory inputs remain distinct. Skipped, aborted, and inconclusive
results do not count as passes or failed executions.

Individual quarantine steps remain nonblocking; regular-test failures remain blocking.
PR and CI quarantine results are published separately with missing output and upload failures
treated as blocking errors. CI requires output for each enabled suite and architecture, so
another suite's TRX cannot hide a testhost startup failure. Quarantine publication uses the
same setup-success guard as execution.
Successful zero-test quarantine TRX files are validated before publication and retained as
artifacts, but not uploaded as test runs because Azure DevOps rejects empty runs. Missing,
malformed, or unsuccessful empty reports remain blocking.
Run summaries and testhost errors are checked even when a report contains test results, so
partial output from an aborted host cannot be accepted as a completed quarantine run.
xUnit `[FAIL]` run diagnostics are treated as ordinary test failures only when their exact
case name matches a failed result in that same TRX; unmatched run errors remain blocking.
The final gate runs even after failed/skipped dependencies, but not after cancellation.
Missing or inaccessible results, incomplete runs, and truncated result retrieval fail explicitly.
Specialized stress, performance, Kerberos, managed-instance, and OneBranch pipelines do not
use this gate.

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
