# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
# See the LICENSE file in the project root for more information.

BeforeAll {
    $scriptPath = Join-Path $PSScriptRoot '..\Test-FailureGate.ps1'
    $gateParameters = @{
        CollectionUri = 'https://dev.azure.com/example/'
        Project = 'Public Project'
        BuildId = 42
    }

    function New-TestResult {
        param(
            [string]$Outcome,
            [string]$Title = 'Namespace.Tests.Method(input: 1)',
            [string]$Storage = 'tests.dll'
        )

        @{
            id = 100
            state = 'Completed'
            automatedTestName = 'Namespace.Tests.Method'
            automatedTestStorage = $Storage
            testCaseTitle = $Title
            outcome = $Outcome
        }
    }
}

Describe 'Build-wide test failure gate' {
    BeforeEach {
        $global:failureGateRuns = @(
            @{ id = 1; state = 'Completed'; totalTests = 1 }
            @{ id = 2; state = 'Completed'; totalTests = 1 }
        )
        $global:failureGateResults = @{
            1 = @((New-TestResult Failed))
            2 = @((New-TestResult Failed))
        }
        Mock Write-Host {}
        Mock Invoke-RestMethod {
            if ($Uri -match '/runs\?') {
                if ($Uri -match '\$skip=0&') {
                    return @{ value = $global:failureGateRuns }
                }
                return @{ value = @() }
            }
            if ($Uri -match '/runs/(\d+)/results\?') {
                $runId = [int]$Matches[1]
                if ($Uri -match '\$skip=0&') {
                    return @{ value = $global:failureGateResults[$runId] }
                }
                return @{ value = @() }
            }
            throw "Unexpected request: $Uri"
        }
    }

    It 'fails when a quarantined case fails in every run' {
        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } |
            Should -Throw '*1 test case(s) failed every completed execution*'
        Should -Invoke Write-Host -ParameterFilter {
            $Object -like '##vso[[]task.logissue type=error[]]*2/2*Namespace.Tests.Method*'
        } -Times 1
    }

    It 'allows a failure when the same case passes on another matrix leg' {
        # Arrange
        $global:failureGateResults[2] = @((New-TestResult Passed))

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } | Should -Not -Throw
    }

    It 'does not let skipped or aborted results hide a consistent failure: <Outcome>' -ForEach @(
        @{ Outcome = 'NotExecuted' }
        @{ Outcome = 'Aborted' }
        @{ Outcome = 'Inconclusive' }
    ) {
        # Arrange
        $global:failureGateResults[2] = @((New-TestResult $Outcome))

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } |
            Should -Throw '*1 test case(s) failed every completed execution*'
    }

    It 'allows a build containing only skipped tests' {
        # Arrange
        $global:failureGateResults[1] = @((New-TestResult NotExecuted))
        $global:failureGateResults[2] = @()
        $global:failureGateRuns[1].totalTests = 0

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } | Should -Not -Throw
    }

    It 'keeps separate theory inputs distinct' {
        # Arrange
        $global:failureGateResults[2] = @((New-TestResult Passed 'Namespace.Tests.Method(input: 2)'))

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } | Should -Throw '*1 test case(s)*'
    }

    It 'keeps different assemblies distinct' {
        # Arrange
        $global:failureGateResults[2] = @((New-TestResult Passed -Storage 'other.dll'))

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } | Should -Throw '*1 test case(s)*'
    }

    It 'groups assembly paths across operating systems and frameworks' {
        # Arrange
        $global:failureGateResults[1] = @((New-TestResult Failed -Storage 'C:\agent\net462\Tests.dll'))
        $global:failureGateResults[2] = @((New-TestResult Passed -Storage '/agent/net10.0/tests.dll'))

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } | Should -Not -Throw
    }

    It 'does not merge case-sensitive theory arguments' {
        # Arrange
        $global:failureGateResults[1] = @((New-TestResult Failed 'Method(input: "a")'))
        $global:failureGateResults[2] = @((New-TestResult Passed 'Method(input: "A")'))

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } | Should -Throw '*1 test case(s)*'
    }

    It 'fails even for a case with only one execution' {
        # Arrange
        $global:failureGateResults[2] = @()
        $global:failureGateRuns[1].totalTests = 0

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } | Should -Throw '*1 test case(s)*'
    }

    It 'reads every run and result page even when the server caps page size' {
        # Arrange
        Mock Invoke-RestMethod {
            if ($Uri -match '/runs\?') {
                if ($Uri -match '\$skip=0&') {
                    return @{ value = @(@{ id = 1; state = 'Completed'; totalTests = 1 }) }
                }
                if ($Uri -match '\$skip=1&') {
                    return @{ value = @(@{ id = 2; state = 'Completed'; totalTests = 2 }) }
                }
                return @{ value = @() }
            }
            if ($Uri -match '/runs/1/results\?' -and $Uri -match '\$skip=0&') {
                return @{ value = @((New-TestResult Failed)) }
            }
            if ($Uri -match '/runs/2/results\?' -and $Uri -match '\$skip=0&') {
                return @{ value = @((New-TestResult NotExecuted)) }
            }
            if ($Uri -match '/runs/2/results\?' -and $Uri -match '\$skip=1&') {
                return @{ value = @((New-TestResult Passed)) }
            }
            return @{ value = @() }
        }

        # Act
        & $scriptPath @gateParameters -AccessToken 'test-token'

        # Assert
        Should -Invoke Invoke-RestMethod -Times 1 -ParameterFilter {
            $Uri -match '/runs\?' -and
            $Uri -match 'buildUri=vstfs%3A%2F%2F%2FBuild%2FBuild%2F42' -and
            $Uri.AbsoluteUri -match 'Public%20Project' -and
            $Uri -match '\$skip=0&' -and
            $Headers.Authorization -eq 'Bearer test-token'
        }
        Should -Invoke Invoke-RestMethod -Times 1 -ParameterFilter {
            $Uri -match '/runs/2/results\?' -and $Uri -match '\$skip=1&'
        }
    }

    It 'fails explicitly when the results API fails' {
        # Arrange
        Mock Invoke-RestMethod { throw 'HTTP 403' }

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } | Should -Throw '*HTTP 403*'
    }

    It 'rejects a missing access token' {
        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken '' } | Should -Throw '*access token*'
    }

    It 'rejects an empty run list instead of claiming success' {
        # Arrange
        $global:failureGateRuns = @()

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } | Should -Throw '*No test runs*'
    }

    It 'rejects an empty result set instead of claiming success' {
        # Arrange
        $global:failureGateResults[1] = @()
        $global:failureGateResults[2] = @()
        $global:failureGateRuns[0].totalTests = 0
        $global:failureGateRuns[1].totalTests = 0

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } | Should -Throw '*No test results*'
    }

    It 'rejects incomplete runs instead of treating absent passes as consistent failures' {
        # Arrange
        $global:failureGateRuns[1].state = 'InProgress'

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } | Should -Throw '*not completed*'
    }

    It 'rejects malformed API responses' {
        # Arrange
        Mock Invoke-RestMethod { return @{ count = 0 } }

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } | Should -Throw
    }

    It 'rejects a truncated result set' {
        # Arrange
        $global:failureGateRuns[0].totalTests = 2

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } |
            Should -Throw '*Incomplete results for test run 1*expected 2, received 1*'
    }

    It 'rejects missing automated identities rather than merging unrelated cases' {
        # Arrange
        $global:failureGateResults[1][0].automatedTestName = ''

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } |
            Should -Throw '*missing its automated test identity*'
    }

    It 'keeps different fully qualified methods distinct' {
        # Arrange
        $global:failureGateResults[2] = @((New-TestResult Passed))
        $global:failureGateResults[2][0].automatedTestName = 'OtherNamespace.Tests.Method'

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } | Should -Throw '*1 test case(s)*'
    }

    It 'reports every consistently failing case before failing the task' {
        # Arrange
        $global:failureGateResults[2] = @((New-TestResult Failed 'Method(input: 2)'))

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } | Should -Throw '*2 test case(s)*'
        Should -Invoke Write-Host -Times 2 -Exactly -ParameterFilter {
            $Object -like '##vso[[]task.logissue type=error[]]*'
        }
    }

    It 'escapes logging commands embedded in test names and supplies a build test-tab link' {
        # Arrange
        $global:failureGateResults[1][0].testCaseTitle = "input%`r`n##vso[task.complete]hidden"
        $global:failureGateResults[2] = @()
        $global:failureGateRuns[1].totalTests = 0

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } | Should -Throw '*1 test case(s)*'
        Should -Invoke Write-Host -Times 1 -Exactly -ParameterFilter {
            $Object -match 'input%AZP25%0D%0A##vso' -and
            $Object -notmatch "[`r`n]" -and
            $Object -match '_build/results\?buildId=42&view=ms.vss-test-web.build-test-results-tab' -and
            $Object -match '&runId=1&resultId=100'
        }
    }

    It 'ignores an incomplete outcome rather than treating it as a pass' {
        # Arrange
        $global:failureGateResults[2] = @((New-TestResult InProgress))

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } |
            Should -Throw '*1 test case(s)*'
    }

    It 'rejects a pass result whose publication is incomplete' {
        # Arrange
        $global:failureGateResults[2] = @((New-TestResult Passed))
        $global:failureGateResults[2][0].state = 'InProgress'

        # Act / Assert
        { & $scriptPath @gateParameters -AccessToken 'test-token' } |
            Should -Throw '*pass/fail result*not completed*'
    }

    AfterAll {
        Remove-Variable -Name failureGateRuns, failureGateResults -Scope Global
    }
}

Describe 'Failure gate PowerShell task invocation' {
    It 'returns the expected process exit code for <SecondOutcome>' -ForEach @(
        @{ SecondOutcome = 'Passed'; ExpectedExitCode = 0 }
        @{ SecondOutcome = 'Failed'; ExpectedExitCode = 1 }
    ) {
        # Arrange
        $wrapperPath = Join-Path $TestDrive 'gate-task.ps1'
        $wrapper = @'
function Invoke-RestMethod {
    param($Uri, $Headers, $Method, $TimeoutSec, $MaximumRetryCount, $RetryIntervalSec)
    if ($Uri -match '\$skip=[1-9]') { return @{ value = @() } }
    if ($Uri -match '/runs\?') {
        return @{ value = @(@{ id = 1; state = 'Completed'; totalTests = 2 }) }
    }
    return @{ value = @(
        @{ id = 1; state = 'Completed'; automatedTestStorage = 'tests.dll'
           automatedTestName = 'Tests.Method'; testCaseTitle = 'Method'; outcome = 'Failed' }
        @{ id = 2; state = 'Completed'; automatedTestStorage = 'tests.dll'
           automatedTestName = 'Tests.Method'; testCaseTitle = 'Method'; outcome = '__OUTCOME__' }
    ) }
}
. '__SCRIPT__' -CollectionUri 'https://dev.azure.com/example/' -Project Public `
    -BuildId 42 -AccessToken 'test-token'
'@
        $wrapper.Replace('__OUTCOME__', $SecondOutcome).Replace('__SCRIPT__', $scriptPath) |
            Set-Content -LiteralPath $wrapperPath
        $pwshPath = Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })

        # Act
        & $pwshPath -NoProfile -NonInteractive -Command ". '$wrapperPath'" *> $null

        # Assert
        $LASTEXITCODE | Should -Be $ExpectedExitCode
    }
}
