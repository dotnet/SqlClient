# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
# See the LICENSE file in the project root for more information.

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $ResultsPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Reset before validation so a failed check cannot reuse another suite's decision.
Write-Host '##vso[task.setvariable variable=quarantineHasResults]false'
$files = @(Get-ChildItem -LiteralPath $ResultsPath -Filter '*.trx' -File)
if ($files.Count -eq 0) {
    throw "No quarantine TRX files were produced in '$ResultsPath'."
}

$hasResults = $false
foreach ($file in $files) {
    $settings = [System.Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
    $reader = [System.Xml.XmlReader]::Create($file.FullName, $settings)
    try {
        $document = [System.Xml.XmlDocument]::new()
        $document.XmlResolver = $null
        $document.Load($reader)
    }
    finally {
        $reader.Dispose()
    }

    $namespaces = [System.Xml.XmlNamespaceManager]::new($document.NameTable)
    $namespaces.AddNamespace('t', 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010')
    $summary = $document.SelectSingleNode('/t:TestRun/t:ResultSummary', $namespaces)
    $failedTestNames = @(
        $document.SelectNodes('/t:TestRun/t:Results/t:UnitTestResult[@outcome="Failed"]', $namespaces) |
            ForEach-Object { $_.GetAttribute('testName') }
    )

    # xUnit logs [FAIL] messages as run errors as well as recording failed cases.
    $runErrors = @(
        $document.SelectNodes(
            '//t:RunInfo[@outcome="Error" or @outcome="Failed" or @outcome="Aborted"]',
            $namespaces
        ) | Where-Object {
            $failure = [regex]::Match(
                $_.InnerText.Trim(), '^\[xUnit\.net [^\]]+\]\s+(?<testName>.+) \[FAIL\]$'
            )
            $_.GetAttribute('outcome') -ne 'Error' -or -not $failure.Success -or
                $failedTestNames -cnotcontains $failure.Groups['testName'].Value
        }
    )
    if ($null -eq $summary -or
        $summary.GetAttribute('outcome') -notin @('Completed', 'Passed', 'Failed') -or
        $runErrors.Count -gt 0) {
        throw "Quarantine TRX '$($file.Name)' contains an incomplete or errored test run."
    }

    $results = $document.SelectNodes('/t:TestRun/t:Results/*', $namespaces)
    if ($results.Count -gt 0) {
        $hasResults = $true
        continue
    }

    $counters = $document.SelectSingleNode('/t:TestRun/t:ResultSummary/t:Counters', $namespaces)
    if ($null -eq $counters -or
        $summary.GetAttribute('outcome') -notin @('Completed', 'Passed') -or
        $counters.GetAttribute('total') -ne '0' -or
        $counters.GetAttribute('executed') -ne '0') {
        throw "Quarantine TRX '$($file.Name)' is not a successful zero-test report."
    }

    Write-Host "Quarantine TRX '$($file.Name)' completed with no matching tests."
}

if ($hasResults) {
    Write-Host '##vso[task.setvariable variable=quarantineHasResults]true'
}
