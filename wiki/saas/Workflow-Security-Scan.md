---
title: "Workflow: Security Scan"
---

**Definition ID:** `security-scan`
**Class:** `SecurityScanWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/SecurityScanWorkflow.cs`

## Purpose

The Security Scan workflow checks a pull request for leaked secrets and vulnerable dependencies before anyone is asked to approve the merge. It runs no model. It dispatches the Tamma runner's `security-scan` task, reads the report, decides, records the result as an event, and posts it on the pull request.

The [Single Issue Cycle](Workflow-Single-Issue-Cycle) runs it after CI and before the [Code Review Panel](Workflow-Code-Review-Panel).

## Flow

```
Init Inputs
    |
    v
Run Security Scan (runner task, waits on a bookmark)
    |  Received / Timeout / Failed  -- all three are decided, none is dropped
    v
Evaluate Scan  -> status: passed | blocked | unavailable
    |
    v
Emit SECURITY.SCAN.PASSED / .BLOCKED / .UNAVAILABLE
    |
    v
Post Scan Result On PR
    |-- Posted -> outputs (reported = true)  -> Finish
    '-- Failed -> outputs (reported = false) -> Finish
```

## What the runner scans

The scan looks at what the branch adds on top of the pull request's base branch.

| Kind | Scanner | Runs when |
|------|---------|-----------|
| Secrets | gitleaks, over the commits the branch adds | Always. On Linux it is downloaded with a pinned checksum when the runner has none |
| Dependencies | The platform's dependency review | The repository has the dependency graph |
| Dependencies | `npm audit --package-lock-only` | A `package-lock.json` is tracked and `npm` is installed |
| Dependencies | `dotnet list package --vulnerable` | A solution or project is tracked, the .NET SDK is installed, and the repo variable `TAMMA_SCAN_DOTNET` is `true` |
| Static analysis | semgrep, over the changed files | semgrep is installed on the runner |

Each scanner reports `ran`, `unavailable` (with the reason) or `not_applicable`. A scanner that could not run, or that had to cut its input, is never reported as clean.

## The three results

Tamma decides from the scanners and the findings in the report. It does not trust the report's own `status` field.

| Result | When | What happens next in the cycle |
|--------|------|-------------------------------|
| `blocked` | The branch adds a finding of severity high or critical (or a severity Tamma does not know) | The findings are posted on the pull request. The issue gets the `needs-human` label. The cycle stops; it never reaches the merge gate |
| `unavailable` | There is no usable report: the run timed out or was not dispatched, the platform has no scan mode, the secrets scanner did not run, the dependencies were not covered, or the findings list was cut | Recorded as not passed, with the reason on the pull request. The cycle goes on to the review panel, and the person at the merge gate decides |
| `passed` | The secrets scanner ran, the dependencies were covered, and nothing high or critical was found | The cycle goes on to the review panel. A missing semgrep is named in the comment but does not change the result |

Details that matter:

- **Dependencies are "covered"** when the platform's dependency review ran, or when no local dependency scanner was unavailable.
- **Findings the base branch already has** in the same file are listed as "already on the base branch" and do not block. A vulnerable dependency in a new lockfile is new, and blocks.
- **A block is never downgraded.** If the run is marked failed but its report lists a blocking finding, the result is still `blocked`.
- **Overriding a block** is the action `effect:security.scan.override` in the action matrix. Nothing in Tamma performs it: a person overrides by merging the pull request themselves.

## The branch under scan is only data

- The scan is dispatched on the pull request's **base branch**, so the workflow file and the scan script are the base branch's copies. The job checks out the pull request branch only to read it.
- The scripts run only when they match the SHA-256 hashes pinned in the workflow file. If one does not match, nothing runs and the scan is `unavailable`. The base branch should also be protected so that `github-actions[bot]` cannot push to it; see [GitHub Integration](GitHub-Integration).
- gitleaks takes its rules and ignore file from the base branch and ignores `gitleaks:allow` comments.
- `npm audit` runs on copies of the lockfiles in an empty directory, against the public registry (or the repo variable `TAMMA_SCAN_NPM_REGISTRY`). The branch's `.npmrc` is never read.
- semgrep scans copies of the changed files, with the base branch's `.semgrepignore` (or none), and ignores `nosemgrep` comments.
- `dotnet restore` runs code from the branch's project files, so the dotnet check is off unless the repository owner turns it on. When on, it runs without the job's token.
- The report carries the rule, file and line of a secret. It never carries the secret.
- Secret values from the runner's environment are removed from the report and the log tail before they leave the runner.

## The report is for one commit

The report names the commit that was scanned. The runner checks the branch is still at that commit when it collects the result, and the Tamma API drops a report that is for another commit. In both cases the scan is `unavailable`.

The cycle uses the same commit again later: see "Only the judged commit is merged" on the [Single Issue Cycle](Workflow-Single-Issue-Cycle) page.

## When the runner is too old

The scan needs runner 1.28.0 on the base branch. If the runner is older, the scan is not dispatched. The workflow reports `unavailable` with `runnerOutdated = true`, and the pull request comment says how to upgrade. The cycle then hands the issue to a person instead of ending in an error. See [GitHub Integration](GitHub-Integration) for the upgrade steps.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | Repository in `owner/repo` form |
| `branchName` | string | The pull request branch |
| `baseBranch` | string | The branch the pull request targets (default `main`) |
| `issueNumber` | int | Issue number |
| `prNumber` | int | Pull request number |
| `tenantId` | string | Owning tenant |
| `round` | int | Optional rework round (default 0). Each round's scan run gets its own session id, so a re-scan after a gap fix never reuses the first run |

## Outputs

| Output | Type | Description |
|--------|------|-------------|
| `status` | string | `passed`, `blocked` or `unavailable` |
| `detail` | string | The reason, in plain words |
| `findingsCount` | int | Findings in the report |
| `headSha` | string | The commit the report is for (empty when there is no usable report) |
| `runnerOutdated` | bool | The base branch's runner is too old to scan |
| `reported` | bool | The result was posted on the pull request |
| `error` | string | Why it was not posted |

The caller must check `reported`. The cycle treats a result that could not be posted as a failure.

## Events

| Event | Meaning |
|-------|---------|
| `SECURITY.SCAN.PASSED` | The scan passed |
| `SECURITY.SCAN.BLOCKED` | The scan found a high or critical finding the branch adds |
| `SECURITY.SCAN.UNAVAILABLE` | There was no usable result. Not passed |

---

_See also: [Code Review Panel](Workflow-Code-Review-Panel) | [Single Issue Cycle](Workflow-Single-Issue-Cycle) | [Merge Approval](Workflow-Merge-Approval) | [GitHub Integration](GitHub-Integration) | [Workflows Index](Workflows)_
