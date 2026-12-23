# Workflow: Desktop Subtask

| | |
|---|---|
| **Definition ID** | `desktop-subtask` |
| **Definition** | The signed flow store, one file per version (see [Brain flow files](Brain-Cell-Model#brain-flow-files)) |
| **Rules** | `apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/DesktopCyclePolicy.cs` |
| **Started by** | The bridge, when a [Desktop Issue Cycle](Workflow-Desktop-Issue-Cycle) fans out (`ElsaBrainCellBridgeService.SpawnAsync`, `apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/BrainCellBridgeService.cs:580`). A client cannot start it directly. |
| **Waits** | One bookmark per step (`WaitForDesktopStepActivity`) |

Line references without a path point into the source file above.

## Purpose

One part of a fanned-out **non-code** issue (docs, chore and the other non-code kinds). The parts of a code issue run [Desktop Coding](Workflow-Desktop-Coding) instead, so coding always goes through the coding workflow, with no nested children. This workflow runs the same Elsa shell as the issue cycle with fewer stages: `implement`, `verify` and `repair`.

There is no `plan` and no `review`; `verify` success completes the child. Attempt counts and gate flags are the same as in the [Desktop Issue Cycle](Workflow-Desktop-Issue-Cycle#how-a-receipt-moves-the-cycle). The 40-receipt limit applies to v1 only.

A child cannot ask the person. When it is out of attempts or blocked it ends as `escalated`, and its parent carries on: the parent implements again with what the child left ([Work does not end unfinished](Workflow-Desktop-Issue-Cycle#work-does-not-end-unfinished)).

The part gets the parent's `assumptions` (what Tamma chose, never the person's answers) and `verify` compares the result with the original request and the existing behaviour too. What a part assumes goes up to the parent at fan-in. See [Desktop Issue Cycle](Workflow-Desktop-Issue-Cycle#the-original-request-and-the-assumptions).

## How it is started

When the parent's implement stage fans out, the bridge starts each child with the parent as Elsa parent, the same correlation id, and the parent's tenant, pool, run id and versions. Each child runs until its first step. The parent is then resumed onto its fan-in bookmark, and the client receives all child first steps in one `spawn_sub_workflows` response. If any child fails to start, all started children are cancelled and the call returns `fan_out_failed`.

## Fan-in

The client posts the parent's `next-step` with the children's results. The bridge checks each child: it belongs to the caller's tenant, its parent is this instance, it has finished, and its reported outcome equals its real `brainOutcome` output. A mismatch is rejected by the bridge before fan-in resumes.

## Inputs

`issueJson`: the part's `IssueContext` ("Part k/N: ..." title, the parent summary, labels without fan-out labels, the parent's `assumptions`, and the whole request when it did not fit in the summary).

## Outputs

`brainOutcome`: `completed`, `escalated` or `halted`. The parent moves to `verify` only if every child is `completed`. An `escalated` child makes a v2 parent implement again; a `halted` (cancelled) child ends the parent with `child_not_completed`.

## Events

The shared shell records Desktop v2 run and stage events. A child that is blocked or asks for approval escalates directly.

---

_See also: [Desktop Issue Cycle](Workflow-Desktop-Issue-Cycle) · [Brain cell model](Brain-Cell-Model) · [Workflows](Workflows)_
