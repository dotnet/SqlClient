# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
# See the LICENSE file in the project root for more information.

[CmdletBinding()]
param(
    [string]$SourceRef = $env:SYSTEM_PULLREQUEST_SOURCEBRANCH,
    [string]$TargetRef = $env:SYSTEM_PULLREQUEST_TARGETBRANCH,
    [string]$SourceCommit = $env:SYSTEM_PULLREQUEST_SOURCECOMMITID,
    [string]$CollectionUri = $env:SYSTEM_COLLECTIONURI,
    [string]$AccessToken = $env:SYSTEM_ACCESSTOKEN
)

$ErrorActionPreference = 'Stop'

function Check-VerifiedSync {
    # Match Invoke-GitHubSync.ps1's mapping, including slashes in servicing branch names.
    if ($TargetRef -cnotmatch '\Arefs/heads/internal/(main|release/.+)\z') {
        Write-Host 'Running MDS CI: the PR target is not a supported sync branch.'
        return $false
    }
    $branch = $Matches[1]
    if ($SourceRef -cne "refs/heads/dev/autosync/github-$branch") {
        Write-Host 'Running MDS CI: the PR source does not match the sync branch for its target.'
        return $false
    }
    $upstreamRef = "refs/heads/$branch"

    if ($SourceCommit -notmatch '\A[0-9a-f]{40}\z') {
        Write-Host 'Running MDS CI: the PR source commit is unavailable.'
        return $false
    }

    # Use the immutable merge checkout, not the current (possibly advanced) sync branch.
    $refs = @(git rev-parse 'HEAD^2' 'HEAD^{tree}' 'HEAD^2^{tree}' 2>&1)
    if ($LASTEXITCODE -ne 0 -or $refs.Count -ne 3 -or $refs[0] -ne $SourceCommit) {
        Write-Host 'Running MDS CI: could not match the checked-out merge to this PR source commit.'
        return $false
    }
    if ($refs[1] -ne $refs[2]) {
        Write-Host 'Running MDS CI: the PR merge tree differs from the GitHub source tree.'
        return $false
    }

    if ([string]::IsNullOrWhiteSpace($AccessToken) -or [string]::IsNullOrWhiteSpace($CollectionUri)) {
        Write-Host 'Running MDS CI: the upstream build lookup is not configured.'
        return $false
    }

    # The Builds API cannot filter by SHA. Bound the lookup and verify the returned record.
    $ciDefinitionId = 2375 # ADO.Net \CI\sqlclient-ci-github
    $encodedRef = [Uri]::EscapeDataString($upstreamRef)
    $uri = "$($CollectionUri.TrimEnd('/'))/ADO.Net/_apis/build/builds" +
        "?definitions=$ciDefinitionId&branchName=$encodedRef&statusFilter=completed" +
        '&queryOrder=finishTimeDescending&$top=100&api-version=7.1'
    try {
        $response = Invoke-RestMethod -Uri $uri -Method Get -TimeoutSec 15 -MaximumRedirection 0 `
            -Headers @{ Authorization = "Bearer $AccessToken" }
    }
    catch [Microsoft.PowerShell.Commands.HttpResponseException], [System.Net.Http.HttpRequestException],
          [System.Threading.Tasks.TaskCanceledException], [System.TimeoutException] {
        Write-Host "Running MDS CI: the upstream build lookup failed ($($_.Exception.GetType().Name))."
        return $false
    }

    foreach ($build in $response.value) {
        if ($build.id -match '\A[1-9][0-9]*\z' -and
            $build.definition.id -eq $ciDefinitionId -and
            $build.repository.id -eq 'dotnet/SqlClient' -and $build.repository.type -eq 'GitHub' -and
            $build.sourceBranch -ceq $upstreamRef -and $build.sourceVersion -eq $SourceCommit -and
            $build.status -eq 'completed' -and $build.result -in 'succeeded', 'partiallySucceeded') {
            Write-Host "Skipping MDS CI: upstream run $($build.id) ($($build.result)) verified $SourceCommit and its tree matches the PR merge."
            return $true
        }
    }

    Write-Host "Running MDS CI: no successful upstream run found for $SourceCommit in the most recent 100 completed builds on $upstreamRef."
    return $false
}

$skipCi = (Check-VerifiedSync).ToString().ToLowerInvariant()
Write-Host "##vso[task.setvariable variable=skipCi;isOutput=true]$skipCi"
