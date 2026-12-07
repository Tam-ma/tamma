# Workflow: Triage Split

**Definition ID:** `triage-split`
**Class:** `TriageSplitWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TriageSplitWorkflow.cs`

## Purpose

Splits a triaged issue into child issues when the triage decision says `split: true`.

## Steps

1. **Decompose** — [Issue Decomposition](Workflow-Issue-Decomposition) with its own context scan turned off. It reads the findings triage already gathered.
2. **Check size** — fewer than 2 or more than 8 pieces keeps the issue whole (`not-split`).
3. **Create children** — `create-issues` creates the children, blockers first. Each child:
   - gets the parent's `tamma:` labels, so it is already triaged and is never triaged or split again;
   - links to the parent (`Part of #N`);
   - lists the children it waits for (`Blocked by #A, #B`). Blocked children are not picked up for work until their blockers are closed.
4. **Scan each child** — one `triage-context-gathering` run per child, scoped to that child. The child's development cycle reads these findings.

Links are written into the child issue body, so they work on every platform. GitHub's native sub-issue links are a follow-up.

## Outputs

| Output | Description |
|---|---|
| `outcome` | `split`, `not-split`, or `partial` (some children failed; the parent gets `tamma:error`) |
| `childrenJson` | `[{ key, title, number, created }]` |
| `comment` | The list of children, posted on the parent |

The parent keeps its labels plus `tamma:split`, stays open, and is not worked as an issue. When all its children are closed, [Split Parent Acceptance](Workflow-Split-Parent-Acceptance) runs final acceptance on the parent: it closes the parent if the parent's criteria are met, or hands it to a person with the gaps listed. The parent is never re-triaged or re-split.

---

_See also: [Triage Item Cycle](Workflow-Triage-Item-Cycle) | [Workflows Index](Workflows)_
