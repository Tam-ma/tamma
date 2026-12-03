# Workflow: Desktop Subtask

| | |
|---|---|
| **Definition ID** | `desktop-subtask` |
| **Class** | `DesktopSubtaskWorkflow` (shell in `DesktopCycleWorkflowBase`) |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DesktopIssueCycleWorkflow.cs` |
| **Rules** | `apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/DesktopCyclePolicy.cs` |
| **Started by** | The bridge, when a [Desktop Issue Cycle](Workflow-Desktop-Issue-Cycle) fans out (`ElsaBrainCellBridgeService.SpawnAsync`, `apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/BrainCellBridgeService.cs:580`). A client cannot start it directly. |
| **Waits** | One bookmark per step (`WaitForDesktopStepActivity`) |

Line references without a path point into the source file above.

## Purpose

One part of a fanned-out **non-code** issue (docs, chore and the other non-code kinds). The parts of a code issue run [Desktop Coding](Workflow-Desktop-Coding) instead, so coding always goes through the coding workflow, with no nested children. This workflow runs the same Elsa shell as the issue cycle with a shorter stage list:

`implement → verify ⇄ repair → complete`

There is no `plan` and no `review`; `verify` success completes the child. Retry budgets, gate flags and the 40-receipt limit are the same as in the [Desktop Issue Cycle](Workflow-Desktop-Issue-Cycle#how-a-receipt-moves-the-cycle).

## How it is started

When the parent's implement stage fans out, the bridge starts each child with the parent as Elsa parent, the same correlation id, and the parent's tenant, pool, run id and versions. Each child runs until its first step. The parent is then resumed onto its fan-in bookmark, and the client receives all child first steps in one `spawn_sub_workflows` response. If any child fails to start, all started children are cancelled and the call returns `fan_out_failed`.

## Fan-in

The client posts the parent's `next-step` with the children's results. The bridge checks each child: it belongs to the caller's tenant, its parent is this instance, it has finished, and its reported outcome equals its real `brainOutcome` output. A mismatch is rejected by the bridge before fan-in resumes.

## Inputs

`issueJson`: the part's `IssueContext` ("Part k/N: ..." title, the parent summary, labels without fan-out labels).

## Outputs

`brainOutcome`: `completed`, `escalated` or `halted`. The parent moves on only if every child is `completed`.

## Events

The shared shell records Desktop v2 run and stage events. A child that is blocked or asks for approval escalates directly.

---

_See also: [Desktop Issue Cycle](Workflow-Desktop-Issue-Cycle) · [Brain cell model](Brain-Cell-Model) · [Workflows](Workflows)_
