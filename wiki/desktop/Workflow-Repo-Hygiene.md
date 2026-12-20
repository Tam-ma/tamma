---
title: "Workflow: Repo Hygiene"
---

**Definition ID:** `repo-hygiene`
**Class:** `RepoHygieneWorkflow`
**Source:** `apps/tamma-elsa/flows/brain/definitions/repo-hygiene/` (one file per version; see [Brain flow files](Brain-Cell-Model#brain-flow-files)); steps in `apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/RepoGitActivities.cs` (rules in `apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/RepoGitPolicy.cs`)
**Contract:** repo hygiene contract version 1 (`docs/spec/REPO-HYGIENE-CONTRACT.md` in Tamma Desktop)

## Purpose

Makes sure what should be git-ignored is ignored. It checks the repository, proposes `.gitignore` additions and files to untrack, and applies them after a person approves. It never rewrites history: a secret that is already committed stays in history and must be replaced (rotated).

A client starts it through the Tamma Brain bridge (`/internal/brain/v1/workflows/start`, protocol `v2`). It runs in both the Desktop and the SaaS pools. Every step except `approve` runs on the computer that holds the checkout, and the workflow sees step outcomes and counts only.

Files are classified by path and file name only, using `secret-paths.v1.json` (secret, generated and local files).

## Flow Diagram

```
+---------------+  gaps-found / secret-*  +---------+  proposed  +---------+  approved  +-------+
| hygiene-check |------------------------>| propose |----------->| approve |----------->| apply |
+-------+-------+                         +----+----+            +----+----+            +---+---+
        | clean                                | nothing-to-propose    | decline / expired  | applied → fixed
        v                                      v                       v                    | (secret-tracked-rotate if a
      clean              needs-you (or secret-tracked-rotate)      needs-you                |  secret was tracked)
                                                                                            | skipped → needs-you
                                                                                            | failed → failed
                                   all paths end at: report
```

## Steps

| Step | Runs on | Step outcomes it accepts | Next |
|------|---------|--------------------------|------|
| `hygiene-check` | client (`git_action: hygiene-check`) | `clean`, `gaps-found`, `secret-staged`, `secret-tracked` | end `clean`, or `propose` |
| `propose` | client (`git_action: propose`) | `proposed`, `nothing-to-propose` | `approve`, or end |
| `approve` | cell (`WaitForHumanResponseActivity`, `action_approval`, options `approve` / `decline`) | `approve`, `decline`, expiry | `apply`, or end `needs-you` |
| `apply` | client (`git_action: apply`) | `applied`, `skipped` | end |
| `report` | cell | — | sets the output, records the event, writes the terminal directive |

A missing receipt, a `failed` status, or an unexpected outcome ends the run as `failed`. When the check reports an already tracked secret, the run reports `secret-tracked-rotate` even if the fix is applied, skipped, or declined.

## Outputs

| Output | Type | Values |
|--------|------|--------|
| `outcome` | string | `clean`, `fixed`, `needs-you`, `secret-tracked-rotate`, `failed` |

The bridge returns `complete` for `clean` and `fixed`; `not_delivered` for `needs-you`; and `escalate` (reason code = the outcome) for `secret-tracked-rotate` and `failed`.

## Events

Recorded once at `report`, with the workflow id, run id, outcome, the step that ended the run, the `secret` / `generated` / `local` counts, `rulesAdded` and `filesUntracked`. Never paths or file contents.

| Outcome | Event type |
|---------|------------|
| `clean` | `REPO.HYGIENE.CLEAN` |
| `fixed` | `REPO.HYGIENE.APPLIED` |
| `needs-you` | `REPO.HYGIENE.DECLINED` |
| `secret-tracked-rotate` | `REPO.HYGIENE.SECRET_TRACKED` |
| `failed` | `REPO.HYGIENE.FAILED` |

---

_See also: [Git Commit Push](/saas/workflows/git-commit-push) | [Security Scan](/saas/workflows/security-scan) | [Workflows Index](/desktop/workflows)_
