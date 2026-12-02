# Workflow: Desktop Issue Cycle

| | |
|---|---|
| **Definition ID** | `desktop-issue-cycle` |
| **Class** | `DesktopIssueCycleWorkflow` (shell in `DesktopCycleWorkflowBase`) |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DesktopIssueCycleWorkflow.cs` |
| **Rules** | `apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/DesktopCyclePolicy.cs` |
| **Started by** | `POST /internal/brain/v1/workflows/start` with `workflow_id = desktop-issue-cycle`, through `ElsaBrainCellBridgeService.StartAsync` (`apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/BrainCellBridgeService.cs:151`). It is the only workflow a client may start. |
| **Waits** | One bookmark per step (`WaitForDesktopStepActivity`). No timeout in the cell. |

Line references without a path point into the source file above.

## Purpose

Runs one issue as a series of steps that Tamma Desktop executes on the user's computer. The cell decides the next step; the computer runs it and posts a receipt. See [the brain cell model](Brain-Cell-Model).

## Stages

`plan → implement → verify ⇄ repair → review → complete`

| Stage | Role | Model tier | Retries | What the computer is asked to do |
|-------|------|-----------|---------|------------------|
| `plan` | planner | frontier | 2 | Read the code and write an implementation plan (read-only tools, up to 24 turns) |
| `implement` | implementer | balanced | 3 | Implement the plan with tests, then commit (up to 60 turns) |
| `verify` | tester | balanced | 3 | Run build, tests and lint, and report each |
| `repair` | repairer | balanced | 3 (shared with `verify`) | Fix the reported failures without weakening tests, then commit (up to 40 turns) |
| `review` | reviewer | frontier | 2 | Review the change against the issue and plan; approve or list changes |

The step text, checks and tool lists are in `DesktopCyclePolicy.StepFor` (`DesktopCyclePolicy.cs:153`).

### Fan-out

An issue labelled `fanout`, `epic` or `tamma:fanout` splits the first `implement` into 2 [Desktop Subtask](Workflow-Desktop-Subtask) children. `fanout:N` asks for N children (2 to 8) (`DesktopCyclePolicy.cs:106`). Each child gets the issue as "Part k/N" with the fan-out labels removed. When all children are back and every one `completed`, the parent moves to `verify`. Fan-out happens once; a later review revision re-implements in the parent.

## How a receipt moves the cycle

`DesktopCyclePolicy.Advance` (`DesktopCyclePolicy.cs:229`):

| Receipt outcome | Next |
|-----------------|------|
| `Succeeded` | `plan → implement`, `implement → verify`, `repair → verify`, `verify → review`, `review → complete` |
| `NeedsRevision` or `Failed` | Retry the stage while its budget lasts (`verify` failure goes to `repair`, `review` revision goes to `implement`). Over budget → escalate (`retries_exhausted`, or `step_failed` for `Failed`). |
| `Blocked` | Escalate (`blocked`) |
| Fan-in not all `completed` | Escalate (`child_not_completed`) |
| More than 40 receipts | Halt (`step_budget_exhausted`) |

A receipt with `status = succeeded` but `tests_passed`, `lint_passed` or `review_approved` set to `false` counts as `NeedsRevision`. An unreadable receipt counts as `Failed` (`apps/tamma-elsa/src/Tamma.Activities/BrainCell/WaitForDesktopStepActivity.cs:188`). On a retry the brief includes the previous receipt's notes.

## Elsa steps

1. **Init Cycle** (line 84). Builds the cycle state from the `issueJson` input.
2. **Step Loop** (line 115). While the state is not terminal:
   - **Wait For Desktop Step** (line 90). Writes the step (or the fan-out request) to the instance's step mailbox and suspends on a bookmark.
   - **Advance Cycle** (line 108). Applies the receipt to the state.
3. **Finish Cycle** (line 127). Writes the terminal directive: `complete`, `escalate` (with the last stage and reason) or `halt`.

All state is in persisted variables (lines 72–75) and instance properties, so a restart loses nothing.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `issueJson` | string | The wire `IssueContext`: title, summary, labels, language |

The bridge also sets instance properties: tenant, pool, run id, workflow id, pack version and the issue.

## Outputs

`brainOutcome`: `completed`, `escalated` or `halted`.

## Events

None. The cycle does not write to the event store.

## Known gaps

- No time limit in the cell for a step that never returns; the client or gateway must give up.

---

_See also: [Desktop Subtask](Workflow-Desktop-Subtask) · [Brain cell model](Brain-Cell-Model) · [Workflows](Workflows)_
