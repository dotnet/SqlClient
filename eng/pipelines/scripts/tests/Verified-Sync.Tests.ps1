# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
# See the LICENSE file in the project root for more information.

Describe 'MDS CI verification of GitHub syncs' {
    BeforeAll {
        $gateScript = Join-Path $PSScriptRoot '..' 'Check-VerifiedSync.ps1'
        Mock git {
            $global:LASTEXITCODE = $global:verifiedSyncGitExitCode
            $global:verifiedSyncGitRefs
        }
        Mock Invoke-RestMethod { @{ value = @($global:verifiedSyncUpstreamBuild) } }
    }

    BeforeEach {
        $sourceSha = '1' * 40
        $treeSha = '2' * 40
        $global:verifiedSyncGitExitCode = 0
        $global:verifiedSyncGitRefs = @($sourceSha, $treeSha, $treeSha)
        $global:verifiedSyncUpstreamBuild = @{
            id = 123
            definition = @{ id = 2375 }
            repository = @{ id = 'dotnet/SqlClient'; type = 'GitHub' }
            sourceBranch = 'refs/heads/main'
            sourceVersion = $sourceSha
            status = 'completed'
            result = 'succeeded'
        }
        $gateArguments = @{
            SourceRef = 'refs/heads/dev/autosync/github-main'
            TargetRef = 'refs/heads/internal/main'
            SourceCommit = $sourceSha
            CollectionUri = 'https://dev.azure.com/sqlclientdrivers/'
            AccessToken = 'test-token'
        }
    }

    AfterAll {
        Remove-Variable -Scope Global -Name verifiedSyncGitExitCode, verifiedSyncGitRefs, verifiedSyncUpstreamBuild
    }

    It 'skips MDS for a matching merge tree and completed upstream run with result <result>' -ForEach @(
        @{ result = 'succeeded' }
        @{ result = 'partiallySucceeded' }
    ) {
        # Arrange
        $global:verifiedSyncUpstreamBuild.result = $result

        # Act
        $output = & $gateScript @gateArguments 6>&1

        # Assert
        $output.MessageData.Message | Should -Contain '##vso[task.setvariable variable=skipCi;isOutput=true]true'
    }

    It 'keeps MDS when the upstream run does not verify the exact source (<field>)' -ForEach @(
        @{ field = 'sourceVersion'; value = '3' * 40 }
        @{ field = 'sourceBranch'; value = 'refs/heads/release/7.1' }
        @{ field = 'definition'; value = @{ id = 1825 } }
        @{ field = 'repository'; value = @{ id = 'dotnet/Other'; type = 'GitHub' } }
        @{ field = 'status'; value = 'inProgress' }
        @{ field = 'result'; value = 'failed' }
    ) {
        # Arrange
        $global:verifiedSyncUpstreamBuild[$field] = $value

        # Act
        $output = & $gateScript @gateArguments 6>&1

        # Assert
        Should -Invoke Invoke-RestMethod -Exactly -Times 1
        $output.MessageData.Message | Should -Contain '##vso[task.setvariable variable=skipCi;isOutput=true]false'
    }

    It 'verifies the matching upstream branch for <branch>' -ForEach @(
        @{ branch = 'release/7.0' }
        @{ branch = 'release/7.0/hotfix' }
        @{ branch = 'release/7.0-hotfix' }
    ) {
        # Arrange
        $gateArguments.SourceRef = "refs/heads/dev/autosync/github-$branch"
        $gateArguments.TargetRef = "refs/heads/internal/$branch"
        $upstreamRef = "refs/heads/$branch"
        $global:verifiedSyncUpstreamBuild.sourceBranch = $upstreamRef

        # Act
        $output = & $gateScript @gateArguments 6>&1

        # Assert
        $output.MessageData.Message | Should -Contain '##vso[task.setvariable variable=skipCi;isOutput=true]true'
        Should -Invoke Invoke-RestMethod -Exactly -Times 1 -ParameterFilter {
            $Uri.Query.Contains("branchName=$([Uri]::EscapeDataString($upstreamRef))&")
        }
    }

    It 'keeps MDS for ineligible branch mapping: <scenario>' -ForEach @(
        @{ scenario = 'cross-release'; source = 'release/7.0'; target = 'release/7.1' }
        @{ scenario = 'legacy flattened branch'; source = 'release/7.0-hotfix'; target = 'release/7.0/hotfix' }
        @{ scenario = 'feature branch'; source = 'feature/test'; target = 'feature/test' }
        @{ scenario = 'missing release name'; source = 'release/'; target = 'release/' }
    ) {
        # Arrange
        $gateArguments.SourceRef = "refs/heads/dev/autosync/github-$source"
        $gateArguments.TargetRef = "refs/heads/internal/$target"

        # Act
        $output = & $gateScript @gateArguments 6>&1

        # Assert
        $output.MessageData.Message | Should -Contain '##vso[task.setvariable variable=skipCi;isOutput=true]false'
        Should -Not -Invoke git
        Should -Not -Invoke Invoke-RestMethod
    }

    It 'keeps MDS when the checked-out merge does not match the verified source (<index>)' -ForEach @(
        @{ index = 0 } # The checkout belongs to another PR iteration.
        @{ index = 1 } # The merge contains content outside GitHub.
    ) {
        # Arrange
        $global:verifiedSyncGitRefs[$index] = '3' * 40

        # Act
        $output = & $gateScript @gateArguments 6>&1

        # Assert
        $output.MessageData.Message | Should -Contain '##vso[task.setvariable variable=skipCi;isOutput=true]false'
        Should -Not -Invoke Invoke-RestMethod
    }

    It 'keeps MDS when Git cannot resolve the merge parent and trees' {
        # Arrange
        $global:verifiedSyncGitExitCode = 128
        $global:verifiedSyncGitRefs = $null

        # Act
        $output = & $gateScript @gateArguments 6>&1

        # Assert
        $output.MessageData.Message | Should -Contain '##vso[task.setvariable variable=skipCi;isOutput=true]false'
        Should -Not -Invoke Invoke-RestMethod
    }

    It 'keeps MDS when the upstream lookup is unavailable' {
        # Arrange
        Mock Invoke-RestMethod { throw [System.Net.Http.HttpRequestException]::new('Connection failed') }

        # Act
        $output = & $gateScript @gateArguments 6>&1

        # Assert
        $output.MessageData.Message | Should -Contain 'Running MDS CI: the upstream build lookup failed (HttpRequestException).'
        $output.MessageData.Message | Should -Contain '##vso[task.setvariable variable=skipCi;isOutput=true]false'
    }
}
