# GitHub to ADO synchronization

## Pipelines

`sqlclient-sync-github` runs in the internal **ADO.Net** project, with its definition
in GitHub `dotnet/SqlClient`:
[`sqlclient-sync-github-pipeline.yml`](../eng/pipelines/sqlclient-sync-github-pipeline.yml).
It has no push, PR, or scheduled trigger. Its pipeline resource references
`\CI\sqlclient-ci-github` (definition ID 2375) and filters completion events to
`refs/heads/main` and `refs/heads/release/*`.

Automatic runs accept both `succeeded` and `partiallySucceeded` (success with warnings).
YAML alone selects the allowed upstream pipeline; the script does not hard-code
its definition ID, repository, or resource alias. It checks the upstream run's
completion state and result, and verifies its branch and commit against the
triggering resource metadata before modifying ADO. The exact
upstream SHA is synchronized to the destination derived from the upstream branch,
even if that GitHub branch has advanced. Resource-triggered runs do not assume
main: for example, CI on `release/7.0` synchronizes `internal/release/7.0`.

Azure DevOps documents whole-pipeline completion triggers as firing after successful
upstream completion. The generic runtime result check explicitly enforces the two
accepted results and prevents unfinished runs from publishing if trigger settings
change later. It is not a second upstream-pipeline allowlist. See
[pipeline completion triggers](https://learn.microsoft.com/azure/devops/pipelines/process/pipeline-triggers).

The legacy **GitHub ADO mirror sync** pipeline (definition ID 2263) no longer has
a YAML definition on main. Its servicing-branch definitions and schedules remain
unchanged until those branches migrate. Main can still be synchronized manually
by selecting a servicing branch's legacy definition and setting `githubBranch`
to `main` and `targetBranch` to `internal/main`.

## Manual runs

Queue the new pipeline using a GitHub branch containing its YAML and scripts.
This can be main, a servicing branch with the backport, or a feature branch for
pre-merge manual testing. Supply:

- `sourceBranch`: `main` or `release/<name>`, without `refs/heads/`.
- `sourceCommit`: a full 40-character hexadecimal commit SHA, required for manual runs.

Manual runs do not require CI success. The commit must exist and be reachable from
the current fetched source branch tip; an ancestor is valid, but a commit found
only on another branch is not. Invalid branches, missing commits, and Git failures
stop the run before a mirror push or PR update.

The destination is derived, not configurable:

| GitHub source | ADO destination | ADO sync branch |
| --- | --- | --- |
| `main` | `internal/main` | `dev/autosync/github-main` |
| `release/7.0` | `internal/release/7.0` | `dev/autosync/github-release/7.0` |
| `release/7.0/hotfix` | `internal/release/7.0/hotfix` | `dev/autosync/github-release/7.0/hotfix` |
| `release/7.0-hotfix` | `internal/release/7.0-hotfix` | `dev/autosync/github-release/7.0-hotfix` |

The destination branch must already exist. The complete source branch name,
including slashes, is preserved after the `dev/autosync/github-` prefix so distinct
sources cannot share a sync branch or change each other's open PRs. Legacy servicing
branches with slash-flattened names are not renamed automatically. Automatic runs ignore manual source
parameters and always use the triggering CI branch and commit.

Exact-commit runs do not rewind an existing sync branch or overwrite divergent
history. A force-with-lease push rejects concurrent changes instead of losing them.
The pipeline creates or updates a PR; it never enables auto-complete.

## Setup and cutover

1. Land the new pipeline, scripts, and deletion of the legacy YAML definition from
   main together. The deletion must reach **ADO `internal/main`** to remove that
   branch's legacy definition; merging only to GitHub does not change the ADO copy.
2. Create `sqlclient-sync-github` under `\Sync` in ADO.Net, using the existing GitHub
   service connection for `dotnet/SqlClient`, the new YAML path, and default branch
   `refs/heads/main`. Do not override its triggers in the UI.
3. Authorize the upstream pipeline resource, ADO repository `dotnet-sqlclient`, and
   variable group `sqlclient-pipeline-config-v1`. The build service needs repository
   read, contribute, create-branch, force-push permission on the sync branches, and
   contribute-to-pull-requests permissions, plus access to read upstream builds.
4. Set pipeline 2263's default branch for manual and scheduled builds to a retained
   servicing branch, where its YAML still exists. Remove any registered legacy
   main schedule, including UI overrides, and verify main is no longer scheduled.
   Preserve servicing schedules.
5. Verify real completion-triggered runs for both total success and success with
   warnings, checking the resource run ID and mirrored SHA. Failed and canceled
   CI must not cause mirror writes. A manual run alone does not validate completion
   event delivery.
6. Verify manual main/release mapping, branch membership rejection, duplicate and
   delayed completions, and continued legacy servicing schedules.

For servicing migration, backport the new YAML and scripts to each GitHub release
branch before enabling its upstream CI completion flow. Because both pipelines
use the same GitHub repository, resource-triggered runs use the upstream branch's
definition at the upstream commit. The default branch's completion filters must
also include servicing branches, as this definition does. This change does not
alter `sqlclient-ci-github`'s own branch triggers. Once a servicing branch has
migrated, remove its legacy definition and schedule.

The GitHub and ADO checkouts are separate. Scripts come from GitHub; git pushes run
from the ADO checkout with its persisted credentials. Do not substitute the
GitHub-valued `Build.Repository.Name` for the ADO destination repository.

After servicing branches migrate, retire the legacy pipeline. To roll back main,
disable the new pipeline and queue the legacy pipeline using a servicing branch's
definition, with `githubBranch=main` and `targetBranch=internal/main`.

## ADO sync PR build validation

Keep the automatic MDS CI branch policies enabled. Where those pipelines use
the shared CI template, every run starts with a small verification stage. The
stage must not be skipped on ordinary builds because downstream stages use
`succeeded()`, which also considers indirect dependencies; a skipped stage
could skip normal CI. The verification step runs only for PRs in the ADO mirror
with a sync source branch and supported target. For other events, that step is
skipped and the stage succeeds, so full validation continues. For GitHub `main`
and `release/*` sync PRs, the step requires the exact source/target mapping
shown above, including any nested release branch name. It checks that the PR
merge tree is identical to its GitHub source tree and that one of the latest
100 completed `sqlclient-ci-github` builds on the corresponding GitHub branch
passed (success or success with warnings) for the exact source SHA. It does
not trust the PR title or assume that a manually queued sync passed upstream
CI.

Both pipelines' build-service identities need **View builds** on
`sqlclient-ci-github` (2375) for the `System.AccessToken` lookup. If the job cannot
verify the SHA or the merge tree has different content, MDS builds and tests run
as usual. Other PRs, post-merge pushes, schedules, and manual MDS runs continue
through the full build and test stages after the eligibility check. After rollout,
verify that the required policies pass on qualifying
main and servicing sync PRs with only the verification stage run, and that
ordinary PRs still run full validation. Servicing branches need the gate in
their CI YAML before they can short-circuit.

## Local validation

From the repository root, with Pester available:

```console
pwsh -NoProfile -Command '
  Invoke-Pester -Path @(
    "./eng/pipelines/scripts/tests/GitHub-Sync.Tests.ps1"
    "./eng/pipelines/scripts/tests/Verified-Sync.Tests.ps1"
  ) -Output Detailed -CI
'
```

These tests mock ADO REST calls. Mocked-git cases cover orchestration and failure
handling; local temporary-repository cases verify exact-commit pushes and real
branch ancestry without contacting GitHub or ADO.

The verifier-stage YAML regression test can be run separately:

```console
pwsh -NoProfile -Command '
  $config = New-PesterConfiguration
  $config.Run.Path = "./eng/pipelines/scripts/tests/Pipeline-Platforms.Tests.ps1"
  $config.Filter.FullName = @(
    "*Stress pipeline sync-verification dependency*"
    "*CI sync-verification stage execution*"
  )
  Invoke-Pester -Configuration $config
'
```
