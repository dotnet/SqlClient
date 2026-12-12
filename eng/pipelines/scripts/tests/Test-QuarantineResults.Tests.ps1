# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
# See the LICENSE file in the project root for more information.

BeforeAll {
    $scriptPath = Join-Path $PSScriptRoot '..\Test-QuarantineResults.ps1'

    function Write-TestReport {
        param(
            [string] $Path,
            [string] $Outcome = 'Completed',
            [int] $Total = 0,
            [string] $Results = '',
            [string] $RunInfos = ''
        )

        @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results>$Results</Results>
  <ResultSummary outcome="$Outcome">
    <Counters total="$Total" executed="$Total" />
    $RunInfos
  </ResultSummary>
</TestRun>
"@ | Set-Content -LiteralPath $Path
    }
}

Describe 'Quarantine result publication eligibility' {
    BeforeEach {
        $resultsPath = Join-Path $TestDrive ([guid]::NewGuid().ToString())
        New-Item -ItemType Directory -Path $resultsPath | Out-Null
        $trx = Join-Path $resultsPath 'results.trx'
        Mock Write-Host {}
    }

    It 'does not publish a completed report with no matching tests' {
        # Arrange
        Write-TestReport -Path $trx

        # Act
        & $scriptPath -ResultsPath $resultsPath

        # Assert
        Should -Invoke Write-Host -ParameterFilter {
            $Object -eq '##vso[task.setvariable variable=quarantineHasResults]false'
        } -Times 1 -Exactly
        Should -Invoke Write-Host -ParameterFilter {
            $Object -eq '##vso[task.setvariable variable=quarantineHasResults]true'
        } -Times 0
    }

    It 'publishes failed tests even when another report is empty' {
        # Arrange
        Write-TestReport -Path $trx
        Write-TestReport -Path (Join-Path $resultsPath 'failed.trx') -Outcome 'Failed' `
            -Total 1 -Results '<UnitTestResult outcome="Failed" />'

        # Act
        & $scriptPath -ResultsPath $resultsPath

        # Assert
        Should -Invoke Write-Host -ParameterFilter {
            $Object -eq '##vso[task.setvariable variable=quarantineHasResults]true'
        } -Times 1 -Exactly
    }

    It 'rejects a missing results directory' {
        # Act / Assert
        { & $scriptPath -ResultsPath (Join-Path $resultsPath 'missing') } | Should -Throw
    }

    It 'publishes ordinary xUnit error diagnostics backed by failed case records' {
        # Arrange
        Write-TestReport -Path $trx -Outcome 'Failed' -Total 1 `
            -Results '<UnitTestResult testName="Tests.Case" outcome="Failed" />' `
            -RunInfos (
                '<RunInfos><RunInfo outcome="Error"><Text>' +
                '[xUnit.net 00:00:01.00]     Tests.Case [FAIL]' +
                '</Text></RunInfo></RunInfos>'
            )

        # Act
        & $scriptPath -ResultsPath $resultsPath

        # Assert
        Should -Invoke Write-Host -ParameterFilter {
            $Object -eq '##vso[task.setvariable variable=quarantineHasResults]true'
        } -Times 1 -Exactly
    }

    It 'rejects an xUnit failure diagnostic without a matching failed case' -ForEach @(
        @{ TestName = 'Tests.Case'; Outcome = 'Passed' }
        @{ TestName = 'Tests.OtherCase'; Outcome = 'Failed' }
    ) {
        # Arrange
        Write-TestReport -Path $trx -Outcome 'Failed' -Total 1 `
            -Results "<UnitTestResult testName=`"$TestName`" outcome=`"$Outcome`" />" `
            -RunInfos (
                '<RunInfos><RunInfo outcome="Error"><Text>' +
                '[xUnit.net 00:00:01.00]     Tests.Case [FAIL]' +
                '</Text></RunInfo></RunInfos>'
            )

        # Act / Assert
        { & $scriptPath -ResultsPath $resultsPath } | Should -Throw '*incomplete or errored*'
    }

    It 'rejects a host error alongside an ordinary xUnit failure diagnostic' {
        # Arrange
        Write-TestReport -Path $trx -Outcome 'Failed' -Total 1 `
            -Results '<UnitTestResult testName="Tests.Case" outcome="Failed" />' `
            -RunInfos (
                '<RunInfos><RunInfo outcome="Error"><Text>' +
                '[xUnit.net 00:00:01.00]     Tests.Case [FAIL]' +
                '</Text></RunInfo><RunInfo outcome="Error"><Text>Host failed</Text>' +
                '</RunInfo></RunInfos>'
            )

        # Act / Assert
        { & $scriptPath -ResultsPath $resultsPath } | Should -Throw '*incomplete or errored*'
    }

    It 'rejects missing TRX files instead of treating them as zero matching tests' {
        # Act / Assert
        { & $scriptPath -ResultsPath $resultsPath } | Should -Throw '*No quarantine TRX*'
    }

    It 'rejects malformed TRX XML' {
        # Arrange
        '<TestRun>' | Set-Content -LiteralPath $trx

        # Act / Assert
        { & $scriptPath -ResultsPath $resultsPath } | Should -Throw
    }

    It 'rejects partial results whose run outcome is <Outcome>' -ForEach @(
        @{ Outcome = 'Aborted' }
        @{ Outcome = 'Error' }
    ) {
        # Arrange
        Write-TestReport -Path $trx -Outcome $Outcome -Total 1 `
            -Results '<UnitTestResult outcome="Passed" />'

        # Act / Assert
        { & $scriptPath -ResultsPath $resultsPath } | Should -Throw '*incomplete or errored*'
        Should -Invoke Write-Host -ParameterFilter {
            $Object -eq '##vso[task.setvariable variable=quarantineHasResults]true'
        } -Times 0
    }

    It 'rejects nonempty completed reports with a testhost error' {
        # Arrange
        Write-TestReport -Path $trx -Total 1 -Results '<UnitTestResult outcome="Passed" />' `
            -RunInfos (
                '<RunInfos><RunInfo outcome="Error"><Text>Host failed</Text></RunInfo></RunInfos>'
            )

        # Act / Assert
        { & $scriptPath -ResultsPath $resultsPath } | Should -Throw '*incomplete or errored*'
        Should -Invoke Write-Host -ParameterFilter {
            $Object -eq '##vso[task.setvariable variable=quarantineHasResults]true'
        } -Times 0
    }

    It 'rejects an empty report whose outcome is <Outcome>' -ForEach @(
        @{ Outcome = 'Failed' }
        @{ Outcome = 'Aborted' }
        @{ Outcome = 'Error' }
    ) {
        # Arrange
        Write-TestReport -Path $trx -Outcome $Outcome

        # Act / Assert
        { & $scriptPath -ResultsPath $resultsPath } | Should -Throw '*Quarantine TRX*'
    }

    It 'rejects missing result records when the counter reports executed tests' {
        # Arrange
        Write-TestReport -Path $trx -Total 1

        # Act / Assert
        { & $scriptPath -ResultsPath $resultsPath } | Should -Throw '*zero-test report*'
    }

    It 'rejects an empty completed report with a testhost error' {
        # Arrange
        Write-TestReport -Path $trx -RunInfos (
            '<RunInfos><RunInfo outcome="Error"><Text>Host failed</Text></RunInfo></RunInfos>'
        )

        # Act / Assert
        { & $scriptPath -ResultsPath $resultsPath } | Should -Throw '*incomplete or errored*'
    }
}
