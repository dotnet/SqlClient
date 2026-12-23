# Pipeline Script Tests

Pester tests for pipeline helpers, argument templates, and build orchestration.

## Prerequisites

Restore the pinned PowerShell tool and module versions from the repository root:

```console
dotnet tool restore
dotnet build build.proj -t:RestorePowerShellModules
```

The target restores `powershell-modules.json` from the anonymous public SqlClient feed in
`PowerShell.config`; see [module setup](../../../../BUILDGUIDE.md#powershell-modules).

`Build-Orchestration.Tests.ps1` also requires the .NET SDK pinned by
[`global.json`](../../../../global.json), available as `dotnet` on `PATH`.

## Running the tests

Run these commands from the repository root:

```console
dotnet tool run pwsh -- -NoProfile
```

In that PowerShell session:

```powershell
Import-Module Pester
Invoke-Pester ./eng/pipelines/scripts/tests/
```

Add `-Output Detailed` to see per-test results.

## Test files

| File | Covers |
| ---- | ------ |
| `Configure-NetOnlyAccount.Tests.ps1` | SqlServer import and temporary account provisioning/cleanup. |
| `Open-LocalizationPr.Tests.ps1` | `Open-LocalizationPr.ps1` — de-duplication of the scheduled localization pull request. |
| `GitHub-Sync.Tests.ps1` | Exact-commit sync, branch membership, manual destination mapping, CI success/warnings acceptance, and non-rewind protection. |
| `Install-DockerCli.macos.Tests.ps1` | `Install-DockerCli.macos.ps1` — Homebrew bottle selection for the macOS docker CLI. |
| `Pipeline-Arguments.Tests.ps1` | PR build/pack/test argument quoting and the repository's CI variable naming convention. |
| `Pipeline-Platforms.Tests.ps1` | Windows/Linux-only PR validation, macOS job/dependency exclusion, unchanged CI macOS defaults, and platform-ineligible test exclusion in quarantine filters. |
| `Pipeline-XmlDocs.Tests.ps1` | Parallel PR XML documentation validation and parameterized, retry-safe pack artifact routing. |
| `Test-FailureGate.Tests.ps1` | Build-wide case aggregation, complete API pagination, missing/incomplete results, and actionable failure reporting. |
| `Test-QuarantineResults.Tests.ps1` | Successful zero-test quarantine reports, failed test publication, and missing, malformed, or unsuccessful empty reports. |
| `Pipeline-FailureGate.Tests.ps1` | Final PR/CI gate dependencies, token routing, PR quarantine filters, result publication, and cleanup ordering. |
| `Build-Orchestration.Tests.ps1` | Explicit root/standalone PowerShell module restore, MSBuild test filters, dependency-pack ordering/version forwarding, local restore freshness, and generated argument quoting. |

The localization and Docker helper tests mock `git`, `tar`, `Invoke-RestMethod`,
and `Invoke-WebRequest`, so they do not access the network or modify a real
repository. The build-orchestration tests run real MSBuild evaluation and targets
with a recording child CLI stub; they do not restore, build, or pack the driver.
They also evaluate the actual test projects to verify that the forwarded family version sets the
central SqlClient, Abstractions, and Logging package ranges. Stress uses its own central file with
the supplied SqlClient version; Abstractions and Logging are transitive dependencies there.
One restore test creates a synthetic package and consumer inside Pester's temporary `TestDrive`,
using a private local feed and package cache. It reproduces same-version package reuse and verifies
that changing the version restores the updated contents without clearing caches.

The pipeline-argument and platform checks only read the checked-in YAML templates and require
neither a .NET SDK nor a YAML parsing module. Run them alone without a test
directory:

```powershell
$configuration = New-PesterConfiguration
$configuration.Run.Path = @(
    './eng/pipelines/scripts/tests/Pipeline-Arguments.Tests.ps1'
    './eng/pipelines/scripts/tests/Pipeline-Platforms.Tests.ps1'
)
$configuration.TestDrive.Enabled = $false
$configuration.Run.Exit = $true
Invoke-Pester -Configuration $configuration
```

Run the failure-gate suites with Pester; REST requests are mocked and require no Azure DevOps
token or network access:

```powershell
Invoke-Pester -Path @(
    './eng/pipelines/scripts/tests/Test-FailureGate.Tests.ps1'
    './eng/pipelines/scripts/tests/Test-QuarantineResults.Tests.ps1'
    './eng/pipelines/scripts/tests/Pipeline-FailureGate.Tests.ps1'
) -Output Detailed
```

The shared XML documentation validator and its invocation tests live in
[`common/scripts/tests/`](../../common/scripts/tests/). Run that suite with:

```powershell
Invoke-Pester ./eng/pipelines/common/scripts/tests/
```

`DotNetCoreCLI@2` argument strings are not shell scripts: use double quotes to
group property values, particularly paths containing spaces. Single quotes are
passed literally into MSBuild values. Follow the repository's
[pipeline variable naming convention](../../../../.github/instructions/ado-pipelines.instructions.md#variable-naming--avoid-commandarguments-names):
use `dotnetBuildOpts` rather than `buildArguments`, `testArguments`, or `runArguments`.
