# Workflow: Triage Item Cycle

**Definition ID:** `triage-item-cycle`
**Class:** `TriageItemCycleWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TriageItemCycleWorkflow.cs`

## Purpose

Triages one item (an issue or an alert). Triage decides what the item is, how urgent it is, how much of it Tamma can do alone, and whether it should be split. **Triage never starts work on the item.** The development cycle picks it up later and reads the triage results instead of gathering context again.

Runs as a **singleton**: items are triaged one at a time, in the order they were dispatched.

## Steps

```
1. Mark            add tamma:triaging (issues only)
2. Context         triage-context-gathering  → Findings
3. Ambiguity       triage-ambiguity          → clear | clarified | assumed
4. Decision        acceptance criteria (when the issue has none)
                   triage-po-decision        → TriageDecision (panel-reviewed)
5. Split           triage-split              → split | not-split | partial
                   (only when the decision asks for it)
6. Labels          write tamma: labels + post the triage comment
7. Unmark          remove tamma:triaging
```

| Step | Sub-workflow | Wait | Notes |
|---|---|---|---|
| Mark / Unmark | `update-issue-status` | Yes | Adds / removes `tamma:triaging`. |
| Context | `triage-context-gathering` | Yes | Produces the `Findings` document the cycle reuses. |
| Ambiguity | [`triage-ambiguity`](Workflow-Triage-Ambiguity) | Yes | Asks questions only when the issue is unclear. If nobody answers, triage carries on and notes the assumption. |
| Acceptance criteria | `acceptance-criteria-authoring` | Yes | Only when the issue states none. |
| Decision | [`triage-po-decision`](Workflow-Triage-PO-Decision) | Yes | Kind, priority, automation, split. Reviewed by the 4-role panel. |
| Split | [`triage-split`](Workflow-Triage-Split) | Yes | Creates linked child issues. |

## Labels

Tamma writes only labels that start with `tamma:`. Labels people set are read as hints and never count as a triage result.

| Label | Meaning |
|---|---|
| `tamma:<kind>` | `ui-bug`, `backend-bug`, `security-bug`, `feature`, `docs`, `design`, `test`, `investigation`, `chore`, `question` |
| `tamma:p0` … `tamma:p3` | Priority (`p0` most urgent). |
| `tamma:auto` / `tamma:assist` / `tamma:needs-human` | How much Tamma can do alone. |
| `tamma:split` | The issue was split into child issues. It stays open until they are done, then [Split Parent Acceptance](Workflow-Split-Parent-Acceptance) checks it and closes it. |
| `tamma:triaging` | Triage is running. |
| `tamma:error` | Triage failed (context, ambiguity, or a partial split). |

An item is **triaged** when it has a `tamma:` kind label and a `tamma:` automation label. Triaged items, and items marked `tamma:triaging`, `tamma:needs-human` or `tamma:error`, are not picked up by triage again. Split children are created triaged, so they are never triaged or split again.

## Failures

Each failure path attempts to write its failure label and remove `tamma:triaging`. A tracker that fails to confirm removal yields a failed triage result:

| Failure | Label |
|---|---|
| Context or ambiguity step failed | `tamma:error` |
| Acceptance criteria or decision not accepted | `tamma:needs-human` |
| Some child issues could not be created | decision labels + `tamma:error` |

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `itemJson` | string | JSON of the untriaged item |
| `tenantId` | string | Tenant id |

## Outputs

`itemResult` reports `triaged` or `failed`; the cycle emits `TRIAGE.ISSUE.STARTED`, then `TRIAGE.ISSUE.COMPLETED` or `TRIAGE.ISSUE.FAILED`. A re-run of an item that already finished returns its earlier result without running again.

## How the development cycle uses triage

`single-issue-cycle` checks for a triage result (an accepted `TriageDecision`, or `tamma:` kind + automation labels). When it finds one, it reads the triage `Findings` and the clarified requirement and skips its own context gathering and ambiguity scoring. If the findings are missing it gathers context as before.

## Desktop

Desktop runs the same steps in the brain cell, one step at a time on the user's computer. See [Desktop Triage](/desktop/workflows/desktop-triage).

---

_See also: [Issue Triage](Workflow-Issue-Triage) | [Workflows Index](Workflows)_
