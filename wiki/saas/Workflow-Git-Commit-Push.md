---
title: "Workflow: Git Commit Push"
---

**Definition ID:** `git-commit-push`
**Definition:** the signed flow store, one file per version (see [Brain flow files](/desktop/brain-cell-model#brain-flow-files))
**Steps and rules:** `RepoGitActivities.cs` and `RepoGitPolicy.cs` in `apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/`
**Contract:** repo hygiene contract version 1 (`docs/spec/REPO-HYGIENE-CONTRACT.md` in Tamma Desktop)

## Purpose

Coordinates a checked commit and optional push. A client starts it through the Tamma Brain bridge (`/internal/brain/v1/workflows/start`, protocol `v2`). It runs in both the Desktop and the SaaS pools. The optional `agent-push` trigger starts at `push`. An omitted trigger defaults to `agent-commit`.

Every step except `approve` runs on the computer that holds the checkout. The workflow sends one step at a time and reads back a receipt that holds the step outcome and counts. It never sees paths, file names, diffs or commit messages.

Secret files are found by path and file name only, never by reading content. The list is `secret-paths.v1.json`, the same file Tamma Desktop publishes. If a secret file is staged, the run ends as `blocked-secret` before the approval step, so no approval can override it. Nothing rewrites history.

## Flow Diagram

```
+-------+    staged     +---------------+  clean / gaps-found  +---------+  approved  +--------+  committed  +------+
| stage |-------------->| hygiene-check |--------------------->| approve |----------->| commit |------------>| push |
+---+---+               +-------+-------+                      +----+----+            +---+----+             +--+---+
    | nothing-to-commit         | secret-staged / secret-tracked     | decline / expired   | failed              |
    v                           v                                    v                     v                     v
 nothing-to-commit         blocked-secret                         declined               failed      pushed / committed (not-requested)
                                                                                                    / blocked-secret / failed
                                         all paths end at: report
```

## Steps

| Step | Runs on | Step outcomes it accepts | Next |
|------|---------|--------------------------|------|
| `stage` | client (`git_action: stage`) | `staged`, `nothing-to-commit` | `hygiene-check`, or end |
| `hygiene-check` | client (`git_action: hygiene-check`) | `clean`, `gaps-found`, `secret-staged`, `secret-tracked` | `approve`, or end `blocked-secret` |
| `approve` | cell (`WaitForHumanResponseActivity`, `action_approval`, options `approve` / `decline`) | `approve`, `decline`, expiry | `commit`, or end `declined` |
| `commit` | client (`git_action: git-commit-push.commit`) | `committed`, `failed` | `push`, or end |
| `push` | client (`git_action: git-commit-push.push`) | `pushed`, `not-requested`, `blocked-secret` | end |
| `report` | cell | — | sets the output, records the event, writes the terminal directive |

A positive `secret` count at `hygiene-check`, `commit`, or `push` ends the run as `blocked-secret`. A missing receipt or unexpected outcome ends the run as `failed`.

The client must implement the scoped Git actions. Commit checks the approved staged snapshot against the shared list before writing. Push checks the paths added in the push range before sending it.

## Receipts

The client answers each step with a normal step receipt plus these fields:

```json
{"status":"succeeded","outcome":"staged","counts":{"secret":0,"generated":1,"local":2},"rules_added":0,"files_untracked":0}
```

## Outputs

| Output | Type | Values |
|--------|------|--------|
| `outcome` | string | `committed`, `pushed`, `nothing-to-commit`, `blocked-secret`, `declined`, `failed` |

The bridge returns `complete` for `committed`, `pushed` and `nothing-to-commit`; `not_delivered` for `declined`; and `escalate` (reason code = the outcome) for `blocked-secret` and `failed`.

## Events

Recorded once at `report`. The data holds the workflow id, run id, outcome, the step that ended the run, and the `secret` / `generated` / `local` counts. Never paths or file contents.

| Outcome | Event type |
|---------|------------|
| `committed` | `GIT.COMMIT.SUCCESS` |
| `pushed` | `GIT.PUSH.SUCCESS` |
| `nothing-to-commit` | `GIT.COMMIT.SKIPPED` |
| `blocked-secret` | `GIT.COMMIT.BLOCKED` |
| `declined` | `GIT.COMMIT.DECLINED` |
| `failed` at `push` | `GIT.PUSH.FAILED` |
| `failed` elsewhere | `GIT.COMMIT.FAILED` |

A `run.finished` run event with the outcome is also recorded.

## SaaS commit step

The SaaS engine's TDD commit step (`CommitChangesActivity`) runs the same path check over the files it is asked to commit. A secret file stops the commit with `TDD.COMMIT.BLOCKED_SECRET` and records `GIT.COMMIT.BLOCKED` with counts only.

## Partial work after a provider limit (runner 1.10.0+)

The GitHub Actions runner commits only when its agent succeeded, with one exception (port of Tamma Desktop #539). When the agent stopped because the provider's usage limit or credits ran out (`quota_exhausted`), a rate limit was hit (`rate_limited`) or the model is not available to the key (`model_unavailable`), the runner commits the work so far as partial and pushes it, so the next run continues from it:

- the commit message ends `(partial: stopped at <kind>)` and carries the trailer `Tamma-Partial: <kind>`;
- the secret-file check runs first, as for any commit;
- a debug fix whose partial work deleted the plan's regression test is not pushed;
- a conflict resolution that did not finish is never pushed;
- any other agent failure (`agent_failed`) commits nothing.

The run still counts as failed. `result.json` carries `failure_kind`, and `WaitForAgentRunActivity` exposes it as `FailureKind` (null when the agent succeeded). It says why the agent stopped, not that anything was pushed: nothing may have changed, a check may have blocked the commit, or the push may have failed (the error message then says so).

---

_See also: [Repo Hygiene](/desktop/workflows/repo-hygiene) | [Security Scan](/saas/workflows/security-scan) | [Workflows Index](/saas/workflows)_
