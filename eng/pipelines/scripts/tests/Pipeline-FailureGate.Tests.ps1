# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
# See the LICENSE file in the project root for more information.

BeforeAll {
    $pipelineRoot = Join-Path $PSScriptRoot '..\..'
    $gateTemplate = '/eng/pipelines/common/templates/stages/test-failure-gate-stage.yml@self'
    $gate = Get-Content (
        Join-Path $pipelineRoot 'common\templates\stages\test-failure-gate-stage.yml'
    ) -Raw
    $pr = Get-Content (Join-Path $pipelineRoot 'pr\sqlclient-pr-pipeline.yml') -Raw
    $ci = Get-Content (
        Join-Path $pipelineRoot 'common\templates\stages\ci-run-tests-stage.yml'
    ) -Raw
    $core = Get-Content (Join-Path $pipelineRoot 'dotnet-sqlclient-ci-core.yml') -Raw
}

Describe 'Final test failure stage' {
    It 'runs after failed or skipped dependencies but not cancellation' {
        # Act / Assert
        $gate | Should -Match '(?m)^    condition: not\(canceled\(\)\)\s*$'
        $gate | Should -Not -Match 'continueOnError: true'
        $gate | Should -Match 'dependsOn: \$\{\{ parameters.dependsOn \}\}'
    }

    It 'passes build identity explicitly and keeps the token out of command arguments' {
        # Act
        $arguments = [regex]::Match(
            $gate, '(?ms)^              arguments: >-\r?\n(.*?)(?=^            env:)'
        ).Groups[1].Value

        # Assert
        $arguments | Should -Match '-CollectionUri "\$\(System.CollectionUri\)"'
        $arguments | Should -Match '-Project "\$\(System.TeamProjectId\)"'
        $arguments | Should -Match '-BuildId \$\(Build.BuildId\)'
        $arguments | Should -Not -Match 'AccessToken'
        $gate | Should -Match 'SYSTEM_ACCESSTOKEN: \$\(System.AccessToken\)'
        $gate | Should -Match 'filePath: .*eng/pipelines/scripts/Test-FailureGate.ps1'
    }

    It 'waits for all PR platforms, packing, documentation, and coverage' {
        # Act
        $finalStage = $pr.Substring($pr.IndexOf("  - template: $gateTemplate"))

        # Assert
        $finalStage | Should -Match 'each platform in parameters.platforms'
        $finalStage | Should -Match '"test_\$\{\{ platform.displayName \}\}"'
        $finalStage | Should -Match 'variables.stageNamePackDebug'
        $finalStage | Should -Match 'variables.stageNamePackRelease'
        $finalStage | Should -Match '- validate_xml_docs'
        $finalStage | Should -Match '- collect_code_coverage'
        $pr | Should -Match '- eng/pipelines/scripts/\*'
        ([regex]::Matches($finalStage, '- template:')).Count | Should -Be 1
    }

    It 'uses the CI matrix itself for dependencies and conditionally waits for coverage' {
        # Act
        $finalStage = $ci.Substring($ci.IndexOf("- template: $gateTemplate"))

        # Assert
        $finalStage | Should -Match 'each config in parameters.testConfigurations'
        $finalStage | Should -Match 'each image in config.value.images'
        $finalStage | Should -Match '- \$\{\{ image.key \}\}'
        $finalStage | Should -Match 'each stage in parameters.resultGateDependsOn'
        $finalStage | Should -Match (
            'if ne\(length\(parameters.postTestJobs\), 0\) \}\}:\r?\n        - Post_Test'
        )
        $core | Should -Match (
            'resultGatePoolName: \$\{\{ parameters.defaultPoolName \}\}\r?\n' +
            '      resultGateDependsOn:\r?\n        - verify_nuget_packages_stage'
        )
    }

    It 'waits transitively for extension tests and all package builders' {
        # Arrange
        $verification = Get-Content (
            Join-Path $pipelineRoot 'stages\verify-nuget-packages-ci-stage.yml'
        ) -Raw

        # Act
        $dependencies = [regex]::Match(
            $verification, '(?ms)^    dependsOn:\r?\n(.*?)(?=^    \w)'
        ).Groups[1].Value

        # Assert
        foreach ($package in @('abstractions', 'azure', 'logging', 'sqlserver', 'sqlclient')) {
            $dependencies | Should -Match "- build_${package}_package_stage"
        }
    }
}

Describe 'PR quarantine in <RelativePath>' -ForEach @(
    @{ RelativePath = 'pr\jobs\test-buildproj-job.yml' }
    @{ RelativePath = 'pr\jobs\test-sqlclientmanual-job.yml' }
) {
    BeforeAll {
        $job = Get-Content (Join-Path $pipelineRoot $RelativePath) -Raw
        $tasks = @([regex]::Matches(
            $job, '(?ms)^      - task: DotNetCoreCLI@2\r?\n.*?(?=^      - |\z)'
        ) | ForEach-Object { $_.Value })
    }

    It 'keeps regular failures blocking and flaky failures nonblocking' {
        # Act / Assert
        $tasks.Count | Should -Be 2
        $tasks[0] | Should -Not -Match 'continueOnError|TestFilters='
        $tasks[1] | Should -Match "displayName: 'Flaky:"
        $tasks[1] | Should -Match 'continueOnError: true'
        $tasks[1] | Should -Match '-p:TestFilters="category=flaky&category!=failing"'
        $tasks[1] | Should -Match '-p:TestCodeCoverage=false'
    }

    It 'runs quarantine after regular failures only when prerequisite setup succeeded' {
        # Act
        $marker = $job.IndexOf('variable=testSetupSucceeded]true')
        $regular = $job.IndexOf('      - task: DotNetCoreCLI@2')

        # Assert
        $marker | Should -BeGreaterThan 0
        $marker | Should -BeLessThan $regular
        $tasks[1] | Should -Match ([regex]::Escape(
            "condition: and(succeededOrFailed(), eq(variables['testSetupSucceeded'], 'true'))"
        ))
    }

    It 'preserves separate regular and quarantine TRX output' {
        # Arrange
        $publish = Get-Content (
            Join-Path $pipelineRoot 'pr\steps\publish-test-results-step.yml'
        ) -Raw

        # Act / Assert
        $tasks[0] | Should -Match ([regex]::Escape(
            '-p:TestResultsFolderPath="${{ variables.testResultsPath }}"'
        ))
        $tasks[1] | Should -Match ([regex]::Escape(
            '-p:TestResultsFolderPath="${{ variables.testResultsPath }}/flaky"'
        ))
        $publish | Should -Match ([regex]::Escape(
            'testResultsFiles: ${{ parameters.testResultsPath }}/*.trx'
        ))
    }

}

Describe 'PR test result completeness' {
    BeforeAll {
        $publish = Get-Content (
            Join-Path $pipelineRoot 'pr\steps\publish-test-results-step.yml'
        ) -Raw
        $publishers = @([regex]::Matches(
            $publish, '(?ms)^  - task: PublishTestResults@2\r?\n.*?(?=^  - |\z)'
        ) | ForEach-Object { $_.Value })
    }

    It 'cannot satisfy missing quarantine output with regular results' {
        # Act / Assert
        $publishers.Count | Should -Be 2
        $publishers[0] | Should -Match ([regex]::Escape(
            'testResultsFiles: ${{ parameters.testResultsPath }}/*.trx'
        ))
        $publishers[1] | Should -Match ([regex]::Escape(
            'testResultsFiles: ${{ parameters.testResultsPath }}/flaky/*.trx'
        ))
        foreach ($publisher in $publishers) {
            $publisher | Should -Match 'failTaskOnMissingResultsFile: true'
            $publisher | Should -Not -Match 'continueOnError: true'
        }
    }

    It 'requires quarantine results after an attempted run but not failed prerequisite setup' {
        # Act / Assert
        $publishers.Count | Should -Be 2
        $publishers[1] | Should -Match ([regex]::Escape(
            "condition: and(succeededOrFailed(), eq(variables['testSetupSucceeded'], 'true'))"
        ))
        $publishers[1] | Should -Match (
            'testRunTitle: "\$\{\{ parameters.platformDisplayName \}\}_' +
            '\$\{\{ parameters.testDisplayName \}\}_flaky"'
        )
    }
}

Describe 'PR manual quarantine configuration' {
    It 'retains test partitions, credentials, and cleanup ordering' {
        # Arrange
        $job = Get-Content (
            Join-Path $pipelineRoot 'pr\jobs\test-sqlclientmanual-job.yml'
        ) -Raw
        $tasks = @([regex]::Matches(
            $job, '(?ms)^      - task: DotNetCoreCLI@2\r?\n.*?(?=^      - |\z)'
        ) | ForEach-Object { $_.Value })

        # Act
        $cleanup = $job.IndexOf('mode: cleanup')
        $quarantine = $job.IndexOf("displayName: 'Flaky:")

        # Assert
        foreach ($task in $tasks) {
            $task | Should -Match '-p:TestSet=\$\{\{ parameters.testSet \}\}'
            $task | Should -Match 'SQLCLIENT_NETONLY_PASSWORD: \$\(netOnlyPassword\)'
            $task | Should -Match 'SQLCLIENT_NETONLY_REQUIRED: ''true'''
        }
        $cleanup | Should -BeGreaterThan $quarantine
    }
}
