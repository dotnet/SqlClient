<#
.SYNOPSIS
    Syncs a GitHub branch into an Azure DevOps repository via a pull request.

.DESCRIPTION
    This script fetches a branch from a public GitHub repository, pushes its
    tip or an explicitly validated commit to a sync branch in the ADO repo,
    then creates or updates a pull request targeting the specified ADO branch.

    If there are no new commits (the branches are already in sync), the script
    exits cleanly with no changes.

.PARAMETER GitHubRepoUrl
    The HTTPS clone URL of the public GitHub repository.

.PARAMETER GitHubBranch
    The branch to sync from GitHub (e.g. "main").

.PARAMETER GitHubCommit
    Optional full commit SHA to sync instead of the branch tip. The commit must
    be reachable from GitHubBranch. Exact-commit runs require an existing target
    branch and never rewind the sync branch.

.PARAMETER TargetBranch
    The ADO branch the PR should target (e.g. "internal/main").

.PARAMETER SyncBranchName
    The ADO branch name to push GitHub commits to (e.g. "dev/autosync/github-main").

.PARAMETER AdoOrgUrl
    The Azure DevOps organization URL (e.g. "https://dev.azure.com/org/").

.PARAMETER AdoProject
    The Azure DevOps project name.

.PARAMETER AdoRepoName
    The Azure DevOps repository name.

.PARAMETER AccessToken
    The access token for ADO REST API and git push operations.
    Defaults to the SYSTEM_ACCESSTOKEN environment variable.

.NOTES
    This pipeline is intended to be run only in the internal ADO.Net project.
    It must never be run in the Public project. The GitHub-defined sync pipeline
    runs in ADO.Net after CI completion or explicit manual source validation.
#>

# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.
# See the LICENSE file in the project root for more information.

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$GitHubRepoUrl,

    [Parameter(Mandatory)]
    [string]$GitHubBranch,

    [string]$GitHubCommit,

    [Parameter(Mandatory)]
    [string]$TargetBranch,

    [Parameter(Mandatory)]
    [string]$SyncBranchName,

    [Parameter(Mandatory)]
    [string]$AdoOrgUrl,

    [Parameter(Mandatory)]
    [string]$AdoProject,

    [Parameter(Mandatory)]
    [string]$AdoRepoName,

    [string]$AccessToken = $env:SYSTEM_ACCESSTOKEN
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

#region Validation
# Validate credentials and ref syntax before fetching or changing local Git state.
# An omitted SHA retains the legacy callers' branch-tip synchronization behavior.
if ([string]::IsNullOrWhiteSpace($AccessToken)) {
    throw "Access token is required. Set SYSTEM_ACCESSTOKEN or pass -AccessToken."
}
if ($GitHubCommit -and $GitHubCommit -notmatch '^[0-9a-fA-F]{40}$') {
    throw 'GitHubCommit must be a full 40-character hexadecimal commit SHA.'
}
git check-ref-format "refs/heads/$GitHubBranch"
if ($LASTEXITCODE -ne 0) {
    throw "Invalid GitHub source branch '$GitHubBranch'."
}
#endregion

#region Helper Functions

function Invoke-AdoApi {
    <#
    .SYNOPSIS
        Calls an Azure DevOps REST API endpoint.
    #>
    param(
        [Parameter(Mandatory)][string]$Uri,
        [string]$Method = 'GET',
        [object]$Body = $null
    )

    # Use the pipeline identity for every REST call without including its token
    # in URLs or diagnostic output.
    $headers = @{
        'Authorization' = "Bearer $AccessToken"
        'Content-Type'  = 'application/json'
    }

    $params = @{
        Uri     = $Uri
        Method  = $Method
        Headers = $headers
    }

    # GET requests have no payload; serialize update bodies here so callers can
    # describe PR operations using PowerShell objects instead of hand-built JSON.
    if ($null -ne $Body) {
        $params['Body'] = ($Body | ConvertTo-Json -Depth 10)
    }

    $response = Invoke-RestMethod @params -ErrorAction Stop
    return $response
}

function Get-CommitSummary {
    <#
    .SYNOPSIS
        Returns a markdown-formatted list of commits between two refs.
    #>
    param(
        [Parameter(Mandatory)][string]$BaseRef,
        [Parameter(Mandatory)][string]$HeadRef,
        [int]$MaxCommits = 50
    )

    # Limit the rendered log so large batched syncs do not produce oversized PR
    # descriptions. The head ref is the selected commit, not a moving branch tip.
    $logOutput = git log --oneline "$BaseRef..$HeadRef" -n $MaxCommits 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "Could not retrieve commit log: $logOutput"
        return "_(commit log unavailable)_"
    }

    $lines = @($logOutput -split "`n" | Where-Object { $_ -match '\S' })
    if ($lines.Count -eq 0) {
        return "_(no commits)_"
    }

    $summary = ($lines | ForEach-Object { "- ``$_``" }) -join "`n"

    # Report truncation separately so reviewers know the displayed list is partial.
    $totalCount = (git rev-list --count "$BaseRef..$HeadRef" 2>&1)
    if ($LASTEXITCODE -eq 0 -and [int]$totalCount -gt $MaxCommits) {
        $summary += "`n`n_...and $($totalCount - $MaxCommits) more commit(s)._"
    }

    return $summary
}

#endregion

#region Git Operations

Write-Host "=== GitHub to ADO Sync ==="
Write-Host "GitHub : $GitHubRepoUrl @ $GitHubBranch"
Write-Host "ADO    : $AdoProject/$AdoRepoName @ $TargetBranch"
Write-Host "Sync   : $SyncBranchName"
Write-Host ""

# Configure git identity for any merge commits (shouldn't be needed for
# force-push, but set it defensively).
git config user.email "ado-sync-bot@microsoft.com"
git config user.name "ADO Sync Bot"

# Keep origin as the authenticated ADO destination; GitHub is a separate source remote.
Write-Host "Fetching GitHub branch '$GitHubBranch'..."
$remoteExists = git remote | Where-Object { $_ -eq 'github' }
if ($remoteExists) {
    git remote set-url github $GitHubRepoUrl
} else {
    git remote add github $GitHubRepoUrl
}

# Fetch into an explicit tracking ref so validation uses this run's branch tip,
# including when an older local tracking ref exists or GitHub history has changed.
git fetch github "+refs/heads/${GitHubBranch}:refs/remotes/github/$GitHubBranch" --verbose
if ($LASTEXITCODE -ne 0) {
    throw "Failed to fetch '$GitHubBranch' from GitHub."
}

# Resolve the SHA of the fetched GitHub branch.
$branchTip = git rev-parse --verify "github/$GitHubBranch"
if ($LASTEXITCODE -ne 0) {
    throw "Failed to resolve SHA for 'github/$GitHubBranch'."
}
$githubSha = $branchTip
if ($GitHubCommit) {
    # Require the supplied object to be the commit itself, rather than silently
    # peeling a tag and substituting a different SHA.
    $githubSha = git rev-parse --verify "${GitHubCommit}^{commit}"
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to resolve GitHub commit '$GitHubCommit'."
    }
    if ($githubSha -ne $GitHubCommit) {
        throw "GitHubCommit '$GitHubCommit' must identify a commit, not a tag object."
    }
    # Finding an object locally is not proof that it belongs to the requested branch.
    # Exit 1 means non-membership; other failures mean ancestry could not be checked.
    git merge-base --is-ancestor $githubSha $branchTip
    if ($LASTEXITCODE -eq 1) {
        throw "Commit '$GitHubCommit' is not reachable from GitHub branch '$GitHubBranch'."
    }
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to verify commit membership in GitHub branch '$GitHubBranch'."
    }
    # Refresh destination refs before checking progress and constructing the push
    # lease, since another run may have updated ADO after checkout.
    git fetch origin --prune
    if ($LASTEXITCODE -ne 0) {
        throw 'Failed to refresh ADO destination branches.'
    }
}
Write-Host "GitHub commit : $githubSha"

# Exact-commit runs must target an existing branch. Keep the legacy initial-sync
# path available to callers that omit GitHubCommit.
$targetRef = git rev-parse --verify "origin/$TargetBranch" 2>&1
$targetExists = ($LASTEXITCODE -eq 0)
if ($GitHubCommit -and -not $targetExists) {
    throw "ADO destination branch '$TargetBranch' does not exist."
}

if ($targetExists) {
    Write-Host "Target HEAD : $targetRef"
}

# Check if the sync branch already exists in origin.
$syncRef = git rev-parse --verify "origin/$SyncBranchName" 2>&1
$syncBranchExists = ($LASTEXITCODE -eq 0)

if ($syncBranchExists -and $syncRef -eq $githubSha) {
    # A duplicate completion needs neither another push nor another PR comment.
    Write-Host ""
    Write-Host "Sync branch is already at GitHub HEAD. Nothing to do."
    return
}

if ($GitHubCommit -and $syncBranchExists) {
    # A delayed CI completion may arrive after a newer commit has been mirrored.
    # Leave the newer sync branch in place instead of moving it backward.
    git merge-base --is-ancestor $githubSha $syncRef
    if ($LASTEXITCODE -eq 0) {
        Write-Host 'Sync branch already contains the requested commit. Not rewinding.'
        return
    }
    if ($LASTEXITCODE -ne 1) {
        throw 'Failed to verify whether the sync branch contains the requested commit.'
    }
    # Only forward progress is safe automatically; divergent history requires
    # investigation rather than overwriting an existing mirror update.
    git merge-base --is-ancestor $syncRef $githubSha
    if ($LASTEXITCODE -eq 1) {
        throw 'The requested commit diverges from the sync branch. Refusing to overwrite it.'
    }
    if ($LASTEXITCODE -ne 0) {
        throw 'Failed to verify whether the requested commit advances the sync branch.'
    }
}

# Create the sync branch at the selected SHA, which may be older than GitHub HEAD.
Write-Host ""
Write-Host "Updating sync branch '$SyncBranchName' to GitHub HEAD..."
git checkout -B $SyncBranchName $githubSha --quiet
if ($LASTEXITCODE -ne 0) {
    throw "Failed to create sync branch."
}

if ($GitHubCommit) {
    # The lease closes the race between the earlier fetch and this push. An empty
    # expected SHA requires the branch still to be absent, protecting concurrent creation.
    $expectedSha = if ($syncBranchExists) { $syncRef } else { '' }
    git push origin $SyncBranchName "--force-with-lease=refs/heads/${SyncBranchName}:$expectedSha" --quiet
} else {
    # Preserve the existing force-push contract for legacy branch-tip callers.
    git push origin $SyncBranchName --force --quiet
}
if ($LASTEXITCODE -ne 0) {
    throw "Failed to push sync branch to ADO."
}
Write-Host "Sync branch pushed successfully."

#endregion

#region Pull Request Management

# Describe only commits through the SHA actually pushed, not newer GitHub commits
# that appeared while this run was waiting for CI or an agent.
$commitSummary = if ($targetExists) {
    Get-CommitSummary -BaseRef "origin/$TargetBranch" -HeadRef $githubSha
} else {
    "_(target branch does not exist yet — initial sync)_"
}

# Normalize the ADO org URL (remove trailing slash for consistent URI construction).
$AdoOrgUrl = $AdoOrgUrl.TrimEnd('/')

# URL-encode the project name for REST API calls.
$encodedProject = [Uri]::EscapeDataString($AdoProject)
$encodedRepo = [Uri]::EscapeDataString($AdoRepoName)
$apiBase = "$AdoOrgUrl/$encodedProject/_apis/git/repositories/$encodedRepo"

# Match both source and destination so repeated runs update the same open PR
# without touching unrelated main or servicing synchronization requests.
Write-Host ""
Write-Host "Checking for existing pull requests..."

$encodedSyncBranch = [Uri]::EscapeDataString($SyncBranchName)
$encodedTargetBranch = [Uri]::EscapeDataString($TargetBranch)
$searchUri = "$apiBase/pullrequests?searchCriteria.sourceRefName=refs/heads/$encodedSyncBranch" +
             "&searchCriteria.targetRefName=refs/heads/$encodedTargetBranch" +
             "&searchCriteria.status=active" +
             "&api-version=7.1"

$existingPrs = Invoke-AdoApi -Uri $searchUri
$activePr = $existingPrs.value | Select-Object -First 1

if ($activePr) {
    # An active PR already exists — update its description and add a comment.
    $prId = $activePr.pullRequestId
    Write-Host "Active PR #$prId found. Updating description and posting comment..."

    # Refresh the description to reflect the branch's current contents; leave
    # approval and completion to reviewers.
    $patchUri = "$apiBase/pullrequests/${prId}?api-version=7.1"
    $patchBody = @{
        description = "## Automated GitHub Sync`n`nThis PR was updated automatically by the GitHub sync pipeline.`n`nSource: [dotnet/SqlClient@$GitHubBranch](https://github.com/dotnet/SqlClient/tree/$GitHubBranch)`nSync branch: ``$SyncBranchName```n`n### Latest Commits`n`n$commitSummary`n`n---`n_This PR requires manual review and merge. Auto-complete is not enabled._"
    }
    Invoke-AdoApi -Uri $patchUri -Method 'PATCH' -Body $patchBody | Out-Null
    Write-Host "PR #$prId description updated."

    # Add a dated thread so reviewers can see when automation changed the PR.
    $commentUri = "$apiBase/pullrequests/$prId/threads?api-version=7.1"
    $commentBody = @{
        comments = @(
            @{
                parentCommentId = 0
                content         = "## Sync Update`n`nPR updated by the GitHub sync pipeline on $((Get-Date).ToUniversalTime().ToString('yyyy-MM-dd HH:mm')) UTC.`n`nNew commits from GitHub ``$GitHubBranch``:`n`n$commitSummary"
                commentType     = 1  # Text
            }
        )
        status = 1  # Active
    }
    Invoke-AdoApi -Uri $commentUri -Method 'POST' -Body $commentBody | Out-Null
    Write-Host "Update comment posted to PR #$prId."
} else {
    # Create a reviewable PR when no matching active request exists. Do not set
    # auto-complete, since mirroring does not authorize merging into the target.
    Write-Host "No active PR found. Creating a new pull request..."

    $prUri = "$apiBase/pullrequests?api-version=7.1"
    $prBody = @{
        sourceRefName = "refs/heads/$SyncBranchName"
        targetRefName = "refs/heads/$TargetBranch"
        title         = "[GitHub Sync] Update $TargetBranch from GitHub $GitHubBranch"
        description   = "## Automated GitHub Sync`n`nThis PR was created automatically by the GitHub sync pipeline.`n`nSource: [dotnet/SqlClient@$GitHubBranch](https://github.com/dotnet/SqlClient/tree/$GitHubBranch)`nSync branch: ``$SyncBranchName```n`n### Commits`n`n$commitSummary`n`n---`n_This PR requires manual review and merge. Auto-complete is not enabled._"
    }

    $newPr = Invoke-AdoApi -Uri $prUri -Method 'POST' -Body $prBody
    Write-Host "Created PR #$($newPr.pullRequestId): $($newPr.title)"
}

#endregion

Write-Host ""
Write-Host "=== Sync complete ==="
