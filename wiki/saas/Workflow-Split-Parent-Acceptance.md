---
title: "Workflow: Split Parent Acceptance"
---

**Definition ID:** `split-parent-acceptance`
**Class:** `SplitParentAcceptanceWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/SplitParentAcceptanceWorkflow.cs`
**Rules:** `apps/tamma-elsa/src/Tamma.Core/Acceptance/SplitParentAcceptance.cs`
**Started by:** the [ADL Orchestrator](Workflow-ADL-Orchestrator), without waiting

## Purpose

Closes a split parent once its children are done. When [Triage Split](Workflow-Triage-Split) breaks an issue into child issues, the parent gets `tamma:split` and stays open. It is never triaged or split again.

When no open issue says `Part of #N` for the parent, [Final Acceptance](Workflow-Final-Acceptance) runs on the parent against the parent's own acceptance criteria. If it passes, the parent is closed. If not, a person decides.

## When it starts

Work intake (`PlatformIssueIntakeSource`) looks at `tamma:auto` issues that have `tamma:split`:

- If any open issue says `Part of #N` for the parent, the parent waits.
- If none does, the parent is selected with work item type `split-parent`, and the loop dispatches this workflow instead of the [Single Issue Cycle](Workflow-Single-Issue-Cycle).
- To be sure no child is open, intake reads open issues page by page until it gets an empty page. A short page is not taken as the end. If a page cannot be read, or there are more than 50 pages, the parent waits (fail closed).
- A parent with `tamma:needs-human`, `tamma:error` or `tamma:triaging` is never selected.

A running parent acceptance counts toward the loop's `MaxConcurrent` limit, like a running issue cycle.

## Flow

```
Emit SPLIT_PARENT.ACCEPTANCE.STARTED
  -> final-acceptance on the parent
       (the checkout is the base branch, where the children were merged; no revision budget)
  -> accept and recorded       -> close the parent (tamma:split stays on it)
                                    |-- closed     -> Emit SPLIT_PARENT.CLOSE.SUCCESS   -> outcome closed
                                    '-- not closed -> Emit SPLIT_PARENT.CLOSE.FAILED
                                                      -> comment + tamma:error on the parent -> outcome error
  -> needs_human and recorded  -> Emit SPLIT_PARENT.ACCEPTANCE.NEEDS_HUMAN             -> outcome needs_human
  -> anything else             -> comment + tamma:error on the parent
                                  -> Emit SPLIT_PARENT.ACCEPTANCE.ERROR                -> outcome error
```

## Rules

- **No rework, no new split.** Final acceptance runs with `canRevise = false`, so gaps become `needs_human`. Final acceptance has already written the gaps and `tamma:needs-human` on the parent. A person decides what happens next.
- **Same criteria rules.** Only the parent's triage criteria are checked. A parent with no criteria goes to a person.
- **No single diff.** The verifier is a read-only review run on the base branch itself. The verifier is told the children are merged there and checks each criterion against that code (the `diffNote` input of final acceptance). Agent dispatch allows a review on the branch it judges only when the platform confirms that branch is the repository's default branch, and only with Tamma runner 1.6.0 or later. So `baseBranch` must be the default branch; otherwise the dispatch is refused and the parent is marked `tamma:error`.
- **Author accept.** If the product owner is unsure but every criterion is met, the issue author can reply `/tamma accept`, as in any final acceptance. The parent then closes.
- **Fail closed.** A result that is not recorded on the issue, or a close the tracker does not confirm, marks the parent `tamma:error`, so the loop stops picking it. `tamma:split` stays on the parent, so it is never worked as a normal issue.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `issueNumber` | int | The parent issue |
| `workItemJson` | string | The parent issue |
| `baseBranch` | string | Where the children were merged (default `main`) |
| `tenantId` | string | Owning tenant |

## Outputs

| Output | Description |
|--------|-------------|
| `outcome` | `closed`, `needs_human` or `error` |
| `detail` | Plain-language reason |

## Events

`SPLIT_PARENT.ACCEPTANCE.STARTED`, `SPLIT_PARENT.CLOSE.SUCCESS`, `SPLIT_PARENT.CLOSE.FAILED`, `SPLIT_PARENT.ACCEPTANCE.NEEDS_HUMAN`, `SPLIT_PARENT.ACCEPTANCE.ERROR`. Final acceptance emits its own `ACCEPTANCE.*` events.

## Limits

- Only `tamma:auto` parents are checked. A parent marked `tamma:assist` is closed by a person.
- Children are checked once, when the parent is selected. A child reopened while acceptance runs is not seen.

---

_See also: [Triage Split](Workflow-Triage-Split) | [Final Acceptance](Workflow-Final-Acceptance) | [ADL Orchestrator](Workflow-ADL-Orchestrator) | [Workflows Index](Workflows)_
