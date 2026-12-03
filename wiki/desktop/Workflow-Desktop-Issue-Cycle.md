# Workflow: Desktop Issue Cycle

| | |
|---|---|
| **Definition ID** | `desktop-issue-cycle` |
| **Class** | `DesktopIssueCycleWorkflow` (shell in `DesktopCycleWorkflowBase`) |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DesktopIssueCycleWorkflow.cs` |
| **Rules** | `apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/DesktopCyclePolicy.cs` |
| **Started by** | `POST /internal/brain/v1/workflows/start` with `workflow_id = desktop-issue-cycle`, through `ElsaBrainCellBridgeService.StartAsync` (`apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/BrainCellBridgeService.cs:179`). It is the only workflow a client may start. |
| **Waits** | Durable bookmarks for step receipts, fan-in, and v2 decisions. |

Line references without a path point into the source file above.

## Purpose

Runs one issue as a series of steps that Tamma Desktop executes on the user's computer. The cell decides the next step; the computer runs it and posts a receipt. See [the brain cell model](Brain-Cell-Model).

## Stages

`plan → implement → verify ⇄ repair → sync → review → accept → push → open_pull_request → merge → complete`

The push, pull-request and merge stages run with protocol v2. A v1 run completes after accept.

| Stage | Role | Model tier | Retries | What the computer is asked to do |
|-------|------|-----------|---------|------------------|
| `plan` | planner | frontier | 2 | Read the code and write an implementation plan (read-only tools, up to 24 turns) |
| `implement` | — (code task) or implementer | balanced | 3 | A code task runs [Desktop Coding](Workflow-Desktop-Coding) as a child (see below). A non-code task (docs, chore) implements the plan with tests, then commits (up to 60 turns). |
| `verify` | tester | balanced | 3 | Run build, tests and lint, and report each |
| `repair` | repairer | balanced | 3 (shared with `verify`) | Fix the reported failures without weakening tests, then commit (up to 40 turns) |
| `sync` | implementer | balanced | 3 (shared with `verify`) | Merge the base into the branch. Escalate conflicts in migrations or CI configuration. |
| `review` | reviewer | frontier | 2 | Review the change against the issue and plan, then approve or list changes |
| `accept` | tester, then reviewer | frontier | 2 (shared with `review`) | Final acceptance: mark each acceptance criterion met, unmet or untested, then decide. See below |
| `push`, `open_pull_request`, `merge` | orchestrator | fast | 1 each | Perform the Git action allowed by the client's policy and report the outcome |

The step text, checks and tool lists are in `DesktopCyclePolicy.StepFor` (`DesktopCyclePolicy.cs:255`).

### Implement delegates coding

The issue cycle is the general flow; coding happens in [Desktop Coding](Workflow-Desktop-Coding). The task kind comes from the triage label `tamma:<kind>`, the same kinds as the SaaS cycle's `FlowSwitchByKind`:

- **Code** (`feature`, `ui-bug`, `backend-bug`, `security-bug`, or no kind label): every `implement` pass fans out to `desktop-coding` children. The first pass starts one child, or one per part when the issue is fanned out. After `review` or `accept` sends the work back, one child runs, with the findings in its task. The kind labels go to the child, so a bug task uses `implement-fix`.
- **Not code** (`docs`, `chore`, `design`, `investigation`, `question`, `test`): the single `implement` step, unchanged.

When every child is `completed`, the parent moves to `verify` to check the integrated change. If a child escalates (for example `needs_debug`), the parent escalates with `child_not_completed`. The child's own escalation tells the client why.

The owning seat can cancel a child on its own (`POST /workflows/cancel`). The child ends as `halted`, and the parent's fan-in takes it as not completed, so the parent escalates instead of waiting. Cancelling the parent ends the parent and every unfinished child.

### Fan-out

An issue labelled `fanout`, `epic` or `tamma:fanout` splits the first `implement` into 2 children: [Desktop Coding](Workflow-Desktop-Coding) for a code task, [Desktop Subtask](Workflow-Desktop-Subtask) otherwise. `fanout:N` asks for N children (2 to 8) (`DesktopCyclePolicy.cs:178`). Each child gets the issue as "Part k/N" with the fan-out labels removed. When all children are back and every one `completed`, the parent moves to `verify`. Fan-out happens once; a later review revision re-implements in the parent.

## How a receipt moves the cycle

`DesktopCyclePolicy.Advance` (`DesktopCyclePolicy.cs:344`):

| Receipt outcome | Next |
|-----------------|------|
| `Succeeded` | `plan → implement`, `implement → verify`, `repair → verify`, `verify → sync`, `sync → verify` if the branch changed and `sync → review` otherwise, `review → accept`, then the delivery stages in v2 or completion in v1 |
| `NeedsRevision` or `Failed` | Retry the stage while its budget lasts (`verify` failure goes to `repair`, `review` revision goes to `implement`). When retries run out, a v2 root can pause for guidance. Otherwise the run escalates. |
| `Blocked` | A v2 root can pause for guidance, up to two escalations. A child or a v1 root escalates immediately. |
| Fan-in not all `completed` | Escalate (`child_not_completed`) |
| More than 40 receipts | Halt (`step_budget_exhausted`) |

A receipt with `status = succeeded` but `tests_passed`, `lint_passed` or `review_approved` set to `false` counts as `NeedsRevision`. An unreadable receipt counts as `Failed` (`apps/tamma-elsa/src/Tamma.Activities/BrainCell/WaitForDesktopStepActivity.cs:188`). On a retry the brief includes the previous receipt's notes.

## The accept stage (final acceptance)

The same check as [Final Acceptance](../saas/Workflow-Final-Acceptance), run on the computer. It reads the issue and its acceptance criteria, `git diff base...HEAD` and the last verify results. The tester marks each criterion met, unmet or untested; the reviewer decides. The computer records the result on the issue's tracker with a comment and one `tamma:` label, and writes the per-criterion results and gap list to the run folder's `acceptance.json`. It never adds, splits or rewords criteria.

Desktop sends the status and the four `acceptance` counts (`criteria`, `met`, `unmet`, `untested`). The Elsa cell keeps only those fields for the acceptance receipt. Desktop and the Brain gateway need to support the acceptance receipt for this stage.

| Accept receipt | Next |
|----------------|------|
| `succeeded`, criteria > 0, all met | Delivery (v2) or completion (v1) |
| `succeeded` with any unmet or untested | Treated as `NeedsRevision` |
| `succeeded` with no counts or 0 criteria | Treated as `Blocked`: with no criteria a person decides |
| `NeedsRevision` (gaps) | Back to `implement`. The brief says to fix the gaps in `acceptance.json`. Spends the `review` budget, shared with review rework |
| `Blocked` or budget spent | v2: pauses with **send back / stop**. When the reviewer is unsure and the counts show every criterion met, the user can also choose **accept**. v1: escalates |

## Delivery and decisions

A v2 root can pause for a plan decision, action approval, or guidance on an escalation. It returns `await_human` with a wait ID and the available choices. The client submits its decision to `POST /internal/brain/v1/workflows/respond`. The decision wait defaults to one hour. A child escalates if a step requests approval.

A denied or skipped push or pull request falls back to local merge. If the merge is denied and a pull request is already open, the cycle completes with that delivery. If no pull request was opened, it returns `not_delivered`.

## Elsa steps

The flowchart initializes persisted state, prepares a directive, and waits for a step receipt or a v2 decision. Applying either result returns to the prepare step. On a terminal state, Finish Cycle writes the final directive and outcome.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `issueJson` | string | The wire `IssueContext`: title, summary, labels, language |
| `protocolVersion` | string | Selects the v1 or v2 cycle behavior |

The bridge also sets instance properties: tenant, pool, run id, workflow id, pack version and the issue.

## Outputs

`brainOutcome` records `completed`, `escalated` or `halted`. The v2 terminal directive and run event distinguish `not_delivered` from completion.

## Events

Desktop v2 records events including `run.started`, `stage.changed` and `run.finished`. The client reads them through the brain cell events endpoint.

---

_See also: [Final Acceptance](../saas/Workflow-Final-Acceptance) · [Desktop Subtask](Workflow-Desktop-Subtask) · [Brain cell model](Brain-Cell-Model) · [Workflows](Workflows)_
