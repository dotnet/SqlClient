<#
.SYNOPSIS
    Tests GitHub-to-ADO source validation, destination mapping, and safe mirror updates.
.DESCRIPTION
    Mocked commands isolate orchestration and error paths. Separate local Git
    repositories verify real branch ancestry and exact-SHA pushes. ADO REST calls
    are always mocked, so the suite never updates a real repository or pull request.
#>

BeforeAll {
    # Resolve the production scripts without depending on the caller's working directory.
    $syncScript = Join-Path $PSScriptRoot '..' 'Sync-GitHubToAdo.ps1'
    $entryScript = Join-Path $PSScriptRoot '..' 'Invoke-GitHubSync.ps1'
    $pipelinePath = Join-Path $PSScriptRoot '..' '..' 'sqlclient-sync-github-pipeline.yml'
    $legacyPipelinePath = Join-Path $PSScriptRoot '..' '..' 'github-sync-pipeline.yml'
}

Describe 'Exact-commit GitHub sync' {
    BeforeAll {
        Mock git {
            # Record native arguments and exit codes across child-script scopes.
            # Each test controls membership and progress without touching a real repository.
            $command = $args -join ' '
            $global:gitCommands += $command
            $global:LASTEXITCODE = 0
            if ($command -eq 'remote') { return 'github' }
            if ($command -like 'rev-parse *github/*') { return $global:branchTip }
            if ($command -like 'rev-parse *^{commit}') { return $global:sourceSha }
            if ($command -like 'rev-parse *origin/internal/*') { return $global:targetSha }
            if ($command -like 'rev-parse *origin/dev/autosync/*') {
                if ($global:syncSha) { return $global:syncSha }
                $global:LASTEXITCODE = 128
                return 'missing sync branch'
            }
            # Distinguish source membership, delayed completion, and forward progress:
            # all three use merge-base but protect different synchronization boundaries.
            if ($command -eq "merge-base --is-ancestor $global:sourceSha $global:branchTip") {
                $global:LASTEXITCODE = $global:membershipExitCode
            }
            elseif ($command -like "merge-base --is-ancestor $global:sourceSha *") {
                $global:LASTEXITCODE = $global:olderExitCode
            }
            elseif ($command -like 'merge-base --is-ancestor*') {
                $global:LASTEXITCODE = $global:forwardExitCode
            }
            if ($command -like 'log --oneline*') { return '1111111 validated commit' }
            if ($command -like 'rev-list --count*') { return '1' }
        }
        Mock Invoke-RestMethod {
            # Model completed-build reads and PR creation through the same mocked API,
            # allowing assertions that invalid sources never reach a write operation.
            $global:restCalls += @{ Uri = $Uri; Method = $Method; Body = $Body }
            if ($Uri -like '*/_apis/build/builds/*') { return $global:ciBuild }
            if ($Method -eq 'GET') { return @{ value = @() } }
            return @{ pullRequestId = 42; title = 'Sync' }
        }
    }

    BeforeEach {
        # Keep the branch tip ahead of the validated SHA so fetching latest main
        # cannot accidentally satisfy tests intended to verify exact-commit synchronization.
        $global:sourceSha = '1' * 40
        $global:branchTip = '2' * 40
        $global:targetSha = '3' * 40
        $global:syncSha = $null
        $global:membershipExitCode = 0
        $global:olderExitCode = 1
        $global:forwardExitCode = 0
        $global:gitCommands = @()
        $global:restCalls = @()
        $syncArguments = @{
            GitHubRepoUrl = 'https://github.com/dotnet/SqlClient.git'
            GitHubBranch = 'main'
            GitHubCommit = $global:sourceSha
            TargetBranch = 'internal/main'
            SyncBranchName = 'dev/autosync/github-main'
            AdoOrgUrl = 'https://dev.azure.com/sqlclientdrivers/'
            AdoProject = 'ADO.Net'
            AdoRepoName = 'dotnet-sqlclient'
            AccessToken = 'test-token'
        }
        # Save the caller's environment before simulating Azure Pipelines; this keeps
        # fixture values from leaking into other tests or replacing real session settings.
        $environmentNames = @(
            'BUILD_REASON', 'SYSTEM_TEAMPROJECT', 'SYSTEM_COLLECTIONURI',
            'BUILD_REPOSITORY_ID', 'BUILD_SOURCEBRANCH', 'SYSTEM_ACCESSTOKEN',
            'RESOURCES_TRIGGERINGALIAS', 'CI_RUN_ID', 'CI_SOURCE_BRANCH', 'CI_SOURCE_COMMIT'
        )
        $savedEnvironment = @{}
        foreach ($name in $environmentNames) {
            $savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
        }
        # Start with a valid manual run and matching CI metadata. Individual cases
        # change only the field or outcome responsible for the behavior under test.
        $env:BUILD_REASON = 'Manual'
        $env:SYSTEM_TEAMPROJECT = 'ADO.Net'
        $env:SYSTEM_COLLECTIONURI = 'https://dev.azure.com/sqlclientdrivers/'
        $env:BUILD_REPOSITORY_ID = 'dotnet/SqlClient'
        $env:BUILD_SOURCEBRANCH = 'refs/heads/main'
        $env:SYSTEM_ACCESSTOKEN = 'test-token'
        $env:RESOURCES_TRIGGERINGALIAS = 'githubCi'
        $env:CI_RUN_ID = '123'
        $env:CI_SOURCE_BRANCH = 'refs/heads/main'
        $env:CI_SOURCE_COMMIT = $global:sourceSha
        $global:ciBuild = @{
            status = 'completed'
            result = 'succeeded'
            sourceBranch = $env:CI_SOURCE_BRANCH
            sourceVersion = $env:CI_SOURCE_COMMIT
        }
    }

    AfterEach {
        # Restore absent variables as well as populated ones after every scenario.
        foreach ($name in $environmentNames) {
            [Environment]::SetEnvironmentVariable($name, $savedEnvironment[$name])
        }
    }

    It 'Mirrors the exact commit rather than the newer branch tip' {
        # Act
        & $syncScript @syncArguments

        # Assert
        $global:gitCommands | Should -Contain "checkout -B dev/autosync/github-main $global:sourceSha --quiet"
        $global:gitCommands | Should -Contain "log --oneline origin/internal/main..$global:sourceSha -n 50"
        $global:gitCommands | Should -Contain 'push origin dev/autosync/github-main --force-with-lease=refs/heads/dev/autosync/github-main: --quiet'
    }

    It 'Rejects a commit outside the source branch before any push or PR update' {
        # Arrange
        $global:membershipExitCode = 1

        # Act / Assert
        { & $syncScript @syncArguments } | Should -Throw '*not reachable*'
        @($global:gitCommands | Where-Object { $_ -like 'push*' }).Count | Should -Be 0
        $global:restCalls.Count | Should -Be 0
    }

    It 'Rejects a tag object SHA rather than substituting its peeled commit' {
        # Arrange
        $syncArguments.GitHubCommit = '7' * 40

        # Act / Assert
        { & $syncScript @syncArguments } | Should -Throw '*not a tag object*'
        @($global:gitCommands | Where-Object { $_ -like 'push*' }).Count | Should -Be 0
        $global:restCalls.Count | Should -Be 0
    }

    It 'Surfaces git ancestry failures rather than treating them as non-membership' {
        # Arrange
        $global:membershipExitCode = 128

        # Act / Assert
        { & $syncScript @syncArguments } | Should -Throw '*Failed to verify*'
        @($global:gitCommands | Where-Object { $_ -like 'push*' }).Count | Should -Be 0
    }

    It 'Does not rewind a sync branch that already contains the requested commit' {
        # Arrange
        $global:syncSha = '4' * 40
        $global:olderExitCode = 0

        # Act
        & $syncScript @syncArguments

        # Assert
        @($global:gitCommands | Where-Object { $_ -like 'push*' }).Count | Should -Be 0
        $global:restCalls.Count | Should -Be 0
    }

    It 'Uses a lease when advancing an existing sync branch' {
        # Arrange
        $global:syncSha = '4' * 40

        # Act
        & $syncScript @syncArguments

        # Assert
        $global:gitCommands | Should -Contain "push origin dev/autosync/github-main --force-with-lease=refs/heads/dev/autosync/github-main:$global:syncSha --quiet"
    }

    It 'Rejects divergent sync history instead of overwriting it' {
        # Arrange
        $global:syncSha = '4' * 40
        $global:forwardExitCode = 1

        # Act / Assert
        { & $syncScript @syncArguments } | Should -Throw '*diverges*'
        @($global:gitCommands | Where-Object { $_ -like 'push*' }).Count | Should -Be 0
        $global:restCalls.Count | Should -Be 0
    }

    It 'Preserves branch-tip synchronization for legacy callers' {
        # Arrange
        $syncArguments.Remove('GitHubCommit')

        # Act
        & $syncScript @syncArguments

        # Assert
        $global:gitCommands | Should -Contain "checkout -B dev/autosync/github-main $global:branchTip --quiet"
        $global:gitCommands | Should -Contain 'push origin dev/autosync/github-main --force --quiet'
    }

    It 'Maps manual source branch <Branch> to its internal destination' -ForEach @(
        @{ Branch = 'main'; Destination = 'internal/main'; Sync = 'github-main' }
        @{ Branch = 'release/7.0'; Destination = 'internal/release/7.0'; Sync = 'github-release/7.0' }
        @{ Branch = 'release/7.0/hotfix'; Destination = 'internal/release/7.0/hotfix'; Sync = 'github-release/7.0/hotfix' }
        @{ Branch = 'release/7.0-hotfix'; Destination = 'internal/release/7.0-hotfix'; Sync = 'github-release/7.0-hotfix' }
    ) {
        # Act
        & $entryScript -SourceBranch $Branch -SourceCommit $global:sourceSha

        # Assert
        $global:gitCommands | Should -Contain "checkout -B dev/autosync/$Sync $global:sourceSha --quiet"
        $global:gitCommands | Should -Contain "rev-parse --verify origin/$Destination"
        @($global:restCalls | Where-Object { $_.Uri -like '*/_apis/build/*' }).Count | Should -Be 0
        $createdPr = $global:restCalls | Where-Object { $_.Method -eq 'POST' -and $_.Uri -like '*/pullrequests?*' }
        ($createdPr.Body | ConvertFrom-Json).sourceRefName | Should -Be "refs/heads/dev/autosync/$Sync"
    }

    It 'Rejects unsupported manual branch <Branch>' -ForEach @(
        @{ Branch = 'dev/example' }
        @{ Branch = 'release/' }
        @{ Branch = 'refs/heads/main' }
    ) {
        # Act / Assert
        { & $entryScript -SourceBranch $Branch -SourceCommit $global:sourceSha } | Should -Throw '*source branch*'
        $global:gitCommands.Count | Should -Be 0
    }

    It 'Allows manual main synchronization using a feature-branch definition' {
        # Arrange
        $env:BUILD_SOURCEBRANCH = 'refs/heads/dev/paul/sync-trigger'

        # Act
        & $entryScript -SourceBranch main -SourceCommit $global:sourceSha

        # Assert
        $global:gitCommands | Should -Contain 'rev-parse --verify origin/internal/main'
        $global:gitCommands | Should -Contain "checkout -B dev/autosync/github-main $global:sourceSha --quiet"
    }

    It 'Rejects missing or non-exact manual commit <Commit>' -ForEach @(
        @{ Commit = '' }
        @{ Commit = 'HEAD' }
        @{ Commit = '1234567' }
    ) {
        # Act / Assert
        { & $entryScript -SourceBranch main -SourceCommit $Commit } | Should -Throw '*40-character*'
        $global:gitCommands.Count | Should -Be 0
    }

    It 'Accepts automatic CI result <Result> and ignores manual parameters' -ForEach @(
        @{ Result = 'succeeded' }
        @{ Result = 'partiallySucceeded' }
    ) {
        # Arrange
        $env:BUILD_REASON = 'ResourceTrigger'
        $global:ciBuild.result = $Result

        # Act
        # Supply conflicting manual inputs to prove the CI resource owns automatic selection.
        & $entryScript -SourceBranch release/7.0 -SourceCommit ('5' * 40)

        # Assert
        $global:gitCommands | Should -Contain "checkout -B dev/autosync/github-main $global:sourceSha --quiet"
        @($global:restCalls | Where-Object { $_.Uri -like '*/_apis/build/builds/123*' }).Count | Should -Be 1
    }

    It 'Rejects automatic CI result <Result>' -ForEach @(
        @{ Result = 'failed' }
        @{ Result = 'canceled' }
    ) {
        # Arrange
        $env:BUILD_REASON = 'ResourceTrigger'
        $global:ciBuild.result = $Result

        # Act / Assert
        { & $entryScript } | Should -Throw '*successful*'
        $global:gitCommands.Count | Should -Be 0
    }

    It 'Rejects automatic runs whose build does not match the resource metadata' {
        # Arrange
        $env:BUILD_REASON = 'ResourceTrigger'
        $global:ciBuild.sourceVersion = '6' * 40

        # Act / Assert
        { & $entryScript } | Should -Throw '*metadata*'
        $global:gitCommands.Count | Should -Be 0
    }

    It 'Accepts the upstream pipeline and resource alias selected by YAML' {
        # Arrange
        $env:BUILD_REASON = 'ResourceTrigger'
        $env:RESOURCES_TRIGGERINGALIAS = 'servicingBuild'
        $global:ciBuild.definition = @{ id = 1234 }

        # Act
        & $entryScript

        # Assert
        $global:gitCommands | Should -Contain "checkout -B dev/autosync/github-main $global:sourceSha --quiet"
        @($global:restCalls | Where-Object { $_.Uri -like '*/_apis/build/builds/123*' }).Count | Should -Be 1
    }

    It 'Rejects an unfinished upstream run even when its reported result is successful' {
        # Arrange
        $env:BUILD_REASON = 'ResourceTrigger'
        $global:ciBuild.status = 'inProgress'

        # Act / Assert
        { & $entryScript } | Should -Throw '*successful*'
        $global:gitCommands.Count | Should -Be 0
    }

    It 'Rejects automatic runs whose branch does not match the resource metadata' {
        # Arrange
        $env:BUILD_REASON = 'ResourceTrigger'
        $global:ciBuild.sourceBranch = 'refs/heads/release/7.0'

        # Act / Assert
        { & $entryScript } | Should -Throw '*metadata*'
        $global:gitCommands.Count | Should -Be 0
    }

    It 'Maps automatic servicing CI result <Result> to the matching destination' -ForEach @(
        @{ Result = 'succeeded' }
        @{ Result = 'partiallySucceeded' }
    ) {
        # Arrange
        $env:BUILD_REASON = 'ResourceTrigger'
        $env:BUILD_SOURCEBRANCH = 'refs/heads/release/7.0'
        $global:ciBuild.sourceBranch = 'refs/heads/release/7.0'
        $global:ciBuild.result = $Result
        $env:CI_SOURCE_BRANCH = $global:ciBuild.sourceBranch

        # Act
        # A manual main selection must not redirect a servicing completion to internal/main.
        & $entryScript -SourceBranch main -SourceCommit ('5' * 40)

        # Assert
        $global:gitCommands | Should -Contain "checkout -B dev/autosync/github-release/7.0 $global:sourceSha --quiet"
        $global:gitCommands | Should -Contain 'rev-parse --verify origin/internal/release/7.0'
    }

    It 'Rejects automatic completion from an unsupported source branch' {
        # Arrange
        $env:BUILD_REASON = 'ResourceTrigger'
        $global:ciBuild.sourceBranch = 'refs/heads/dev/example'
        $env:CI_SOURCE_BRANCH = $global:ciBuild.sourceBranch

        # Act / Assert
        { & $entryScript } | Should -Throw '*metadata*'
        $global:gitCommands.Count | Should -Be 0
    }

    It 'Removes the legacy definition from main and filters completion to main and servicing branches' {
        # Act
        $legacyExists = Test-Path -LiteralPath $legacyPipelinePath
        $pipeline = Get-Content $pipelinePath -Raw

        # Assert
        $legacyExists | Should -BeFalse
        $pipeline | Should -Match "source: '\\CI\\sqlclient-ci-github'"
        $pipeline | Should -Match '(?m)^\s+- refs/heads/main$'
        $pipeline | Should -Match '(?m)^\s+- refs/heads/release/\*$'
        $pipeline | Should -Not -Match '(?m)^schedules:'
    }

}

Describe 'Sync with local Git repositories' {
        BeforeAll {
            function Invoke-TestGit {
                param([Parameter(ValueFromRemainingArguments)][string[]]$GitArguments)
                # Fail fixture setup on native errors rather than continuing with
                # missing refs; PowerShell's ErrorActionPreference does not enforce this.
                $output = & git @GitArguments
                if ($LASTEXITCODE -ne 0) {
                    throw "Test git command failed: $($GitArguments -join ' ')"
                }
                return $output
            }
        }

        BeforeEach {
            # Keep all repositories under Pester's disposable TestDrive. The source
            # represents GitHub, the bare origin represents ADO, and checkout is the agent.
            $root = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
            $source = Join-Path $root 'github'
            $origin = Join-Path $root 'ado.git'
            $checkout = Join-Path $root 'checkout'
            New-Item -ItemType Directory -Path $source -Force | Out-Null
            Invoke-TestGit @('-C', $source, 'init', '-b', 'main', '--quiet')
            Invoke-TestGit @('-C', $source, 'config', 'user.name', 'Sync test')
            Invoke-TestGit @('-C', $source, 'config', 'user.email', 'sync-test@example.invalid')
            Invoke-TestGit @('-C', $source, 'commit', '--allow-empty', '-m', 'base', '--quiet')
            $base = Invoke-TestGit @('-C', $source, 'rev-parse', 'HEAD')
            # Seed ADO at the common base before advancing GitHub, reproducing a
            # destination that has not yet received the CI-validated source commit.
            Invoke-TestGit @('-C', $source, 'branch', 'internal/main')
            Invoke-TestGit @('clone', '--bare', '--quiet', $source, $origin)
            Invoke-TestGit @('clone', '--quiet', $origin, $checkout)
            # Separate the validated commit from a newer unvalidated tip so assertions
            # can detect a branch-tip push even though both commits belong to main.
            Invoke-TestGit @('-C', $source, 'commit', '--allow-empty', '-m', 'validated', '--quiet')
            $validated = Invoke-TestGit @('-C', $source, 'rev-parse', 'HEAD')
            Invoke-TestGit @('-C', $source, 'commit', '--allow-empty', '-m', 'unvalidated', '--quiet')
            $tip = Invoke-TestGit @('-C', $source, 'rev-parse', 'HEAD')
            $realArguments = @{
                GitHubRepoUrl = $source
                GitHubBranch = 'main'
                GitHubCommit = $validated
                TargetBranch = 'internal/main'
                SyncBranchName = 'dev/autosync/github-main'
                AdoOrgUrl = 'https://dev.azure.com/sqlclientdrivers/'
                AdoProject = 'ADO.Net'
                AdoRepoName = 'dotnet-sqlclient'
                AccessToken = 'test-token'
            }
            # Exercise real Git operations while keeping every ADO PR request offline.
            Mock Invoke-RestMethod {
                if ($Method -eq 'GET') { return @{ value = @() } }
                return @{ pullRequestId = 42; title = 'Sync' }
            }
            # Production Git commands must run in the destination checkout, not the source.
            Push-Location $checkout
        }

        AfterEach {
            # Return to the caller before Pester removes the temporary repositories.
            Pop-Location
        }

        It 'Pushes an ancestor SHA, excluding the newer unvalidated branch tip' {
            # Act
            & $syncScript @realArguments
            $mirrored = Invoke-TestGit @('--git-dir', $origin, 'rev-parse', 'refs/heads/dev/autosync/github-main')

            # Assert
            $mirrored | Should -Be $validated
            $mirrored | Should -Not -Be $tip
            Should -Invoke Invoke-RestMethod -Times 1 -ParameterFilter { $Method -eq 'POST' }
        }

        It 'Rejects a real commit that is not reachable from main' {
            # Arrange
            # Make the unrelated object available locally: rejection must come from
            # branch membership, not merely from failing to find its SHA.
            Invoke-TestGit @('-C', $source, 'checkout', '-b', 'topic', $base, '--quiet')
            Invoke-TestGit @('-C', $source, 'commit', '--allow-empty', '-m', 'topic', '--quiet')
            $realArguments.GitHubCommit = Invoke-TestGit @('-C', $source, 'rev-parse', 'HEAD')
            Invoke-TestGit @('fetch', $source, 'topic', '--quiet')

            # Act / Assert
            { & $syncScript @realArguments } | Should -Throw '*not reachable*'
            $branches = Invoke-TestGit @('--git-dir', $origin, 'for-each-ref', '--format=%(refname)', 'refs/heads/dev/autosync/')
            @($branches).Count | Should -Be 0
            Should -Invoke Invoke-RestMethod -Times 0
        }

        It 'Rejects a missing destination without creating a sync branch' {
            # Arrange
            $realArguments.TargetBranch = 'internal/release/missing'

            # Act / Assert
            { & $syncScript @realArguments } | Should -Throw '*destination branch*does not exist*'
            $branches = Invoke-TestGit @('--git-dir', $origin, 'for-each-ref', '--format=%(refname)', 'refs/heads/dev/autosync/')
            @($branches).Count | Should -Be 0
            Should -Invoke Invoke-RestMethod -Times 0
        }

        It 'Keeps an existing newer sync commit when an older run arrives' {
            # Arrange
            # Simulate another run publishing newer progress before this run starts.
            Invoke-TestGit @('-C', $source, 'push', $origin, "${tip}:refs/heads/dev/autosync/github-main", '--quiet')

            # Act
            & $syncScript @realArguments
            $mirrored = Invoke-TestGit @('--git-dir', $origin, 'rev-parse', 'refs/heads/dev/autosync/github-main')

            # Assert
            $mirrored | Should -Be $tip
            Should -Invoke Invoke-RestMethod -Times 0
    }
}
