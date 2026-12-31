<#
.SYNOPSIS
    Fails a build when a published test case has failures and no passes across its test matrix.

.DESCRIPTION
    Reads every test run and result page for the current build, including retried job attempts.
    Skipped, aborted, and inconclusive outcomes do not count as executions. API failures,
    missing results, and incomplete runs fail explicitly.
#>

# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
# See the LICENSE file in the project root for more information.

[CmdletBinding()]
param(
    [Parameter(Mandatory)][uri]$CollectionUri,
    [Parameter(Mandatory)][string]$Project,
    [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$BuildId,
    [AllowEmptyString()][string]$AccessToken = $env:SYSTEM_ACCESSTOKEN
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($AccessToken)) {
    throw 'A pipeline access token is required to read test results.'
}
if ($CollectionUri.Scheme -ne 'https') {
    throw 'CollectionUri must use HTTPS.'
}

$projectUri = $CollectionUri.AbsoluteUri.TrimEnd('/') + '/' + [uri]::EscapeDataString($Project)
$headers = @{ Authorization = "Bearer $AccessToken" }

function Get-TestApiItems {
    param([string]$PathAndQuery)

    $skip = 0
    do {
        $uri = "$projectUri/_apis/test/$PathAndQuery&`$skip=$skip&`$top=1000&api-version=7.1"
        $response = Invoke-RestMethod -Uri $uri -Headers $headers -Method Get `
            -TimeoutSec 120 -MaximumRetryCount 3 -RetryIntervalSec 2
        if ($null -eq $response.value) {
            throw 'The test-results API returned a response without a result list.'
        }

        $page = @($response.value)
        $page
        $skip += $page.Count
        # Some endpoints cap pages below the requested size; only an empty page ends the list.
    } while ($page.Count -gt 0)
}

$buildUri = [uri]::EscapeDataString("vstfs:///Build/Build/$BuildId")
$runs = @(Get-TestApiItems "runs?buildUri=$buildUri&includeRunDetails=true")
if ($runs.Count -eq 0) {
    throw "No test runs were published for build $BuildId."
}

$cases = [System.Collections.Generic.Dictionary[string, object]]::new(
    [System.StringComparer]::Ordinal
)
$resultCount = 0
foreach ($run in $runs) {
    if ($run.state -ne 'Completed') {
        throw "Test run $($run.id) is not completed (state: $($run.state))."
    }

    $runResults = @(Get-TestApiItems "runs/$([int]$run.id)/results?detailsToInclude=None")
    if ($runResults.Count -ne $run.totalTests) {
        throw "Incomplete results for test run $($run.id): " +
            "expected $($run.totalTests), received $($runResults.Count)."
    }
    $resultCount += $runResults.Count

    foreach ($result in $runResults) {
        if ([string]::IsNullOrWhiteSpace($result.outcome)) {
            throw "A result in test run $($run.id) has no outcome."
        }
        if ($result.outcome -notin @('Passed', 'Failed')) {
            continue
        }
        if ($result.state -ne 'Completed') {
            throw "A pass/fail result in test run $($run.id) is not completed."
        }
        if ([string]::IsNullOrWhiteSpace($result.automatedTestStorage) -or
            [string]::IsNullOrWhiteSpace($result.automatedTestName) -or
            [string]::IsNullOrWhiteSpace($result.testCaseTitle)) {
            throw "A result in test run $($run.id) is missing its automated test identity."
        }

        # Agent paths, OS, and TFM are not identity; theory arguments and name casing are.
        $storage = ($result.automatedTestStorage -split '[\\/]')[-1].ToLowerInvariant()
        $key = ConvertTo-Json -Compress -InputObject @(
            $storage, $result.automatedTestName, $result.testCaseTitle
        )
        if (-not $cases.ContainsKey($key)) {
            $cases[$key] = [pscustomobject]@{
                Storage = $storage
                Name = $result.automatedTestName
                Title = $result.testCaseTitle
                Passed = 0
                Failed = 0
                FailureLink = ''
            }
        }

        $case = $cases[$key]
        if ($result.outcome -eq 'Passed') {
            $case.Passed++
        } else {
            $case.Failed++
            $case.FailureLink = "$projectUri/_build/results?buildId=$BuildId&view=ms.vss-test-web." +
                "build-test-results-tab&runId=$([int]$run.id)&resultId=$([int]$result.id)"
        }
    }
}

if ($resultCount -eq 0) {
    throw "No test results were published for build $BuildId."
}

$failures = @($cases.Values | Where-Object { $_.Failed -gt 0 -and $_.Passed -eq 0 } |
    Sort-Object Storage, Name, Title)
Write-Host "Checked $resultCount results in $($runs.Count) runs, including all published attempts."
foreach ($case in $failures) {
    $message = "$($case.Failed)/$($case.Failed + $case.Passed) executions failed: " +
        "$($case.Storage) :: $($case.Name) :: $($case.Title). $($case.FailureLink)"
    $escaped = $message.Replace('%', '%AZP25').Replace("`r", '%0D').Replace("`n", '%0A')
    Write-Host "##vso[task.logissue type=error]$escaped"
}
if ($failures.Count -gt 0) {
    throw "$($failures.Count) test case(s) failed every completed execution."
}

Write-Host 'No test cases failed every completed execution.'
