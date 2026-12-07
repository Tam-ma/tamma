---
title: "Workflow: Docs Task"
---

**Definition ID:** `docs-task`
**Class:** `DocsTaskWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DocsTaskWorkflow.cs`
**Rules:** `apps/tamma-elsa/src/Tamma.Core/Docs/DocsWork.cs`

## Purpose

Docs Task writes and reviews documentation on a pull request branch. The `tech_writer` role does both. Docs never block a merge: when docs are left undone, Docs Task files a `documentation` issue and the caller carries on.

## Where it runs

Both callers are in the [Single Issue Cycle](Workflow-Single-Issue-Cycle), and both wait for it:

1. **A `docs` task in the plan** (`mode = task`). The plan can give the task a `docType`: `user` (the default), `api` or `runbook`.
2. **The docs impact check** (`mode = impact`), once after the task loop and before Branch Sync. It catches docs the plan missed.

The cycle ignores the result. Whatever Docs Task reports, the loop or the cycle moves on.

## Flow

```
Start (DOCS.TASK.STARTED)
  -> Next step   (task mode: Write; impact mode: Review)
     Write  -> agent run as tech_writer / write-user-docs | write-api-docs | write-runbook
               |-- done   -> DOCS.WRITTEN.SUCCESS -> Next step = Review
               '-- failed -> DOCS.WRITTEN.FAILED  -> failed
     Review -> read-only run as tech_writer / review-docs over the branch diff
               -> DOCS.REVIEW.* (or DOCS.IMPACT.* for the first impact review)
               |-- approve, nothing written -> not-needed
               |-- approve                  -> approved
               |-- changes, fewer than 2 writes -> Write again with the reviewer's notes
               |-- changes after 2 writes   -> needs-human
               '-- no verdict               -> failed
needs-human / failed -> file a "documentation" issue (DOCS.ISSUE.FILED / .FAILED)
                     -> comment on the pull request (names the issue, or says none was filed)
-> DOCS.TASK.COMPLETED -> outputs
```

Bounds: one write and one revision. No loops beyond that.

## Steps

| Step | Role / action | What it does |
|---|---|---|
| Write | `tech_writer` / `write-user-docs`, `write-api-docs` or `write-runbook` | An agent run in the repository's GitHub Actions (runner task `implement`). The agent puts the docs where the project already keeps them, changes docs files only, runs the project's docs build or link check if it has one, and the runner commits to the branch. A revision gets the reviewer's notes in the task's `reviewNotes`. |
| Review | `tech_writer` / `review-docs` | A read-only review run (runner task `review`) over the branch diff. It approves when the docs match the change, or the change needs none. It asks for changes when docs are missing, stale or wrong. A run with no usable verdict fails closed. |
| File issue | — | `create-issues` files one `Docs update needed for #<issue>` issue per work item, with the reason and the reviewer's notes. A comment on the pull request then names the issue, or says it could not be filed, so the person merging sees it. |

The steps name roles and actions only. The provider is the runner's default.

A planned docs task writes under the cycle's task session (`adl-{issue}-task-{index}`), so a restarted cycle counts its commit as that task's work.

## Inputs and outputs

**Inputs:** `repository`, `branchName`, `baseBranch`, `issueNumber`, `prNumber`, `prUrl`, `workItemJson`, `conventions`, `tenantId`, `taskJson`, `taskIndex` (task mode), `mode` (`task` or `impact`), optional `docType`.

| Output | Meaning |
|---|---|
| `success` | `true` for `approved` and `not-needed` |
| `status` | `approved`, `not-needed`, `needs-human` or `failed` |
| `detail` | The reviewer's summary, or why it failed |
| `issueNumber` | The filed docs issue, or `0` |
| `error` | Empty when the docs are done |

## Events

`DOCS.TASK.STARTED`, `DOCS.WRITTEN.SUCCESS` / `.FAILED`, `DOCS.REVIEW.APPROVED` / `.CHANGES_REQUESTED` / `.FAILED`, `DOCS.IMPACT.CHECKED` (with `needed`), `DOCS.IMPACT.UNKNOWN`, `DOCS.ISSUE.FILED` / `.FAILED`, `DOCS.TASK.COMPLETED`. Tags: `issueNumber`, `prNumber`, `repository`, `tenantId`. Data: `mode`, `taskId`, `action`, `writes`, and the verdict or status.

## Not covered

- Docs outside the repository (a separate docs repo or an external wiki).
- The Desktop cycle. Desktop workflows are in the [Desktop wiki](/desktop/workflows).
