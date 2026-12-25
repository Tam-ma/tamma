---
title: "Workflow: Repo Hygiene"
---

**Definition ID:** `repo-hygiene`
**Definition:** the signed flow store, one file per version (see [Brain flow files](Brain-Cell-Model#brain-flow-files))
**Steps and rules:** `RepoGitActivities.cs` and `RepoGitPolicy.cs` in `apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/`
**Contract:** repo hygiene contract version 1 (`docs/spec/REPO-HYGIENE-CONTRACT.md` in Tamma Desktop)

## Purpose

Makes sure what should be git-ignored is ignored. It checks the repository, proposes `.gitignore` additions and files to untrack, and applies them after a person approves. It never rewrites history: a secret that is already committed stays in history and must be replaced (rotated).

A client starts it through the Tamma Brain bridge (`/internal/brain/v1/workflows/start`, protocol `v2`). It runs in both the Desktop and the SaaS pools. Every step except `approve` runs on the computer that holds the checkout, and the workflow sees step outcomes and counts only.

Files are classified by path and file name only, using `secret-paths.v1.json` (secret, generated and local files).

## Steps

| Step | Runs on | Step outcomes it accepts |
|------|---------|--------------------------|
| `hygiene-check` | client (`git_action: hygiene-check`) | `clean`, `gaps-found`, `secret-staged`, `secret-tracked` |
| `propose` | client (`git_action: propose`) | `proposed`, `nothing-to-propose` |
| `approve` | cell (`WaitForHumanResponseActivity`, `action_approval`, options `approve` / `decline`) | `approve`, `decline`, expiry |
| `apply` | client (`git_action: apply`) | `applied`, `skipped` |
| `report` | cell | — |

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
| `needs-you`: the person was asked and declined | `REPO.HYGIENE.DECLINED` |
| `needs-you`: there was nothing to propose, or the approved change was skipped | `REPO.HYGIENE.NEEDS_YOU` |
| `secret-tracked-rotate` | `REPO.HYGIENE.SECRET_TRACKED` |
| `failed` | `REPO.HYGIENE.FAILED` |

---

_See also: [Git Commit Push](/saas/workflows/git-commit-push) | [Security Scan](/saas/workflows/security-scan) | [Workflows Index](/desktop/workflows)_
