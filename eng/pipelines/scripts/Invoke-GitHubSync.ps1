<#
.SYNOPSIS
    Validates a GitHub-defined sync run and maps its source to an ADO branch.
.DESCRIPTION
    Resource-triggered runs use the completed upstream run's branch and exact commit.
    Manual runs require a full commit SHA and a main or release/* source branch.
    Run from an authenticated checkout of the ADO destination repository.
#>

# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
# See the LICENSE file in the project root for more information.

[CmdletBinding()]
param(
    [string]$SourceBranch = $env:SOURCE_BRANCH,
    [string]$SourceCommit = $env:SOURCE_COMMIT
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Keep writes inside the internal project, while allowing definitions on feature
# and servicing branches for manual testing and eventual backports.
if ($env:SYSTEM_TEAMPROJECT -ne 'ADO.Net' -or
    $env:BUILD_REPOSITORY_ID -ne 'dotnet/SqlClient') {
    throw 'The sync pipeline must run in ADO.Net using a GitHub dotnet/SqlClient definition.'
}
# The build-service token authenticates upstream-build reads and ADO PR updates.
if ([string]::IsNullOrWhiteSpace($env:SYSTEM_ACCESSTOKEN)) {
    throw 'SYSTEM_ACCESSTOKEN is required.'
}

if ($env:BUILD_REASON -eq 'ResourceTrigger') {
    # YAML selects the allowed upstream pipeline and supplies its resource metadata.
    # Validate only the run identifier here, without duplicating its name, ID, or alias.
    if ($env:CI_RUN_ID -notmatch '^[0-9]+$') {
        throw 'The triggering resource must supply a valid upstream run ID.'
    }
    # Whole-pipeline completion triggers already require success. Read the build
    # to enforce the exact accepted results and completion state independently of
    # future YAML trigger changes, without coupling this script to a definition.
    $project = [Uri]::EscapeDataString($env:SYSTEM_TEAMPROJECT)
    $org = $env:SYSTEM_COLLECTIONURI.TrimEnd('/')
    $build = Invoke-RestMethod -Uri "$org/$project/_apis/build/builds/$($env:CI_RUN_ID)?api-version=7.1" `
        -Headers @{ Authorization = "Bearer $env:SYSTEM_ACCESSTOKEN" } -Method GET
    # Check source consistency, not pipeline identity: the branch and exact SHA
    # read from the upstream run must match the resource supplied by YAML.
    if ($build.sourceBranch -notmatch '^refs/heads/(main|release/.+)$' -or
        $build.sourceBranch -ne $env:CI_SOURCE_BRANCH -or
        $build.sourceVersion -ne $env:CI_SOURCE_COMMIT) {
        throw 'The upstream run does not match the main or servicing source resource metadata.'
    }
    # Warnings are an accepted CI outcome; failed, canceled, or unfinished builds
    # must not publish a mirror update.
    if ($build.status -ne 'completed' -or $build.result -notin @('succeeded', 'partiallySucceeded')) {
        throw "The upstream run must be successful or successful with warnings; result: $($build.result)."
    }
    # Ignore queue-time manual inputs for automatic runs. Derive both values from
    # the validated upstream run so servicing runs cannot accidentally synchronize main.
    $SourceBranch = $build.sourceBranch.Substring('refs/heads/'.Length)
    $SourceCommit = $build.sourceVersion
    Write-Information "Syncing upstream run $($env:CI_RUN_ID), result $($build.result), branch $SourceBranch, commit $SourceCommit." -InformationAction Continue
}
elseif ($env:BUILD_REASON -ne 'Manual') {
    # Manual runs deliberately bypass CI-result requirements, but other trigger
    # types have no supported source-selection contract.
    throw "Unsupported sync trigger: $($env:BUILD_REASON)."
}

# Apply the same source contract to both paths. Branch membership is checked by
# the shared script after fetching; requiring a full SHA prevents moving-ref inputs.
if ($SourceBranch -ne 'main' -and $SourceBranch -notmatch '^release/.+$') {
    throw 'The source branch must be main or release/<name>, without a refs/heads/ prefix.'
}
if ($SourceCommit -notmatch '^[0-9a-fA-F]{40}$') {
    throw 'A full 40-character hexadecimal source commit SHA is required.'
}

# Execute GitHub's script from the authenticated ADO checkout. Derive destination
# names from the source, and name the ADO repository explicitly because the
# pipeline's own repository identity belongs to GitHub.
# Preserve the complete source branch name: flattening slashes to hyphens would
# make distinct sources such as release/7.0/hotfix and release/7.0-hotfix share a PR branch.
& "$PSScriptRoot/Sync-GitHubToAdo.ps1" `
    -GitHubRepoUrl 'https://github.com/dotnet/SqlClient.git' `
    -GitHubBranch $SourceBranch `
    -GitHubCommit $SourceCommit `
    -TargetBranch "internal/$SourceBranch" `
    -SyncBranchName "dev/autosync/github-$SourceBranch" `
    -AdoOrgUrl $env:SYSTEM_COLLECTIONURI `
    -AdoProject $env:SYSTEM_TEAMPROJECT `
    -AdoRepoName 'dotnet-sqlclient'
