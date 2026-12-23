# Workflow: ADL Orchestrator

| | |
|---|---|
| **Definition ID** | `adl-orchestrator` |
| **Class** | `AdlOrchestratorWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/AdlOrchestratorWorkflow.cs` |
| **Started by** | Itself: each run starts the next one at the end (`DispatchAdlActivity`, line 228). `AdlLoopWatchdogService` starts a new run when the loop has stalled, but only after the loop has run once (`apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/AdlLoopWatchdogService.cs`). No in-repo code starts the first run. |
| **Waits** | The cooldown delay (a timer, so the instance is suspended) |

Line references without a path point into the source file above.

Production runs with the stop switch on (`Adl__Stopped` in `docker/docker-compose.prod.yml`) until SaaS opens. Runs a person starts are not affected.

## Purpose

The autonomous development loop (ADL). Each run picks one work item, starts a [Single Issue Cycle](Workflow-Single-Issue-Cycle) for it without waiting, sleeps for the cooldown, and then starts a fresh run of itself.

A failing step does not stop the loop: the workflow uses continue-with-incidents (line 52), so the restart at the end is still reached.

Platform intake uses the active tenant for tracker reads. A split child is eligible once the tracker confirms all its blockers are closed. A split parent waits while any child (`Part of #N`) is open. Once none is open, it is selected as a `split-parent` work item and goes to [Split Parent Acceptance](Workflow-Split-Parent-Acceptance) instead of the issue cycle.

## Steps

1. **Load Config** (line 82, `InitAdlConfigActivity`). Resolves repository, issue labels, bot assignee, base branch, cooldown, max issues per run, emergency stop, spend cap and tenant from the inputs and `configJson`.
2. **Check Stop Switch** (line 108, `CheckStopSwitchActivity`). While the operator stop switch (`Adl:Stopped`, or the stop file) or the config's emergency stop is on, the run selects and starts nothing, neither a triage nor a cycle.
   - `Stop` → **Exit (Limits)** (line 217) → cooldown. The loop stays alive and checks again on the next run.
   - `Continue` → step 3.
3. **Select Work Item** (line 119). First reads the repository's GitHub App installation settings (`GET /api/engine/installation-settings?repo=`) on every run, so a change applies on the next pass:
   - **Auto-run off** → selects nothing (`NothingFound`; `ADL.WORKITEM.SELECT.COMPLETED` carries `autoRun: false`). Only runs a person starts happen.
   - **Trigger labels** set → they replace the loop's issue labels.
   - **Default branch** set → the cycle is dispatched against it instead of the loop's `baseBranch`.
   - The settings cannot be read → selects nothing and records `ADL.WORKITEM.SELECT.FAILED` (fail closed).
   - A repository with no installation of the tenant gets the defaults (auto-run on, the loop's own labels and branch).

   It then looks in order at platform issues with the labels, then `ready` items in opted-in Tamma tracker projects, then untriaged issues (`apps/tamma-elsa/src/Tamma.Activities/ADL/SelectWorkItemActivity.cs:17`).
   - `NothingFound` → **Exit (No Issues)** (line 209) → cooldown.
   - `NeedsTriage` → **Dispatch Triage** (line 136, [Issue Triage](Workflow-Issue-Triage)) → cooldown.
   - `Selected` → step 4.
4. **Check Limits** (line 147). Stops on the operator stop switch, the config's emergency stop, too many active instances, or the spend cap.
   - `Stop` → **Exit (Limits)** (line 217) → cooldown.
   - `Continue` → **Dispatch Issue Cycle** (line 166) starts [Single Issue Cycle](Workflow-Single-Issue-Cycle) without waiting → cooldown. A `split-parent` work item starts [Split Parent Acceptance](Workflow-Split-Parent-Acceptance) instead. Running instances of both count toward the active-instance limit.
5. **Cooldown** (line 182) emits the `ADL.COOLDOWN` audit events. **Cooldown Wait** (line 198) is a timer of at least 1 second.
6. **Dispatch ADL** (line 228) starts the next run with the same config and tenant → finish.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `configJson` | string | ADL config, including `limits.*`. Policy: the tenant start route refuses it, as it does `issueLabels` and `botAssignee`; owners and admins set them in the tenant's config |
| `tenantId` | string | Tenant scope; also the budget owner |
| `issueLabels` | string[] | Labels that mark work for Tamma (the installation's trigger labels win when set) |
| `botAssignee` | string | Assignee to use |
| `baseBranch` | string | Base branch for cycles (the installation's default branch wins when set) |

## Outputs

None. Exit reasons (`noIssues`, `limitsReached`) are recorded by `SetExitReasonActivity`.

## Dispatches

| Child | When | Waits |
|-------|------|-------|
| [Issue Triage](Workflow-Issue-Triage) | Untriaged issues found | See that page |
| [Single Issue Cycle](Workflow-Single-Issue-Cycle) | A work item was selected and limits allow | No |
| `adl-orchestrator` (next run) | Always, after the cooldown | No |

## Events

Each activity emits `<EventType>.STARTED/.COMPLETED/.FAILED` for these types: `ADL.CONFIG.INIT`, `ADL.STOP.CHECK`, `ADL.WORKITEM.SELECT`, `ADL.TRIAGE.DISPATCH`, `ADL.LIMITS.CHECK`, `ADL.CYCLE.DISPATCH`, `ADL.COOLDOWN`, `ADL.EXIT`. `ADL.STOP.CHECK.COMPLETED` and `ADL.LIMITS.CHECK.COMPLETED` carry the stop reason. The self-dispatch emits `ADL.SELF.DISPATCH`; the watchdog emits `ADL.LOOP.STALLED`, `ADL.LOOP.REARMED` and `ADL.LOOP.REARM_SKIPPED`, in the loop's organization, or as platform events when it names none.

## Known gaps

- Only one item is dispatched per run, then the loop sleeps for the whole cooldown.
- The comment at line 46 says there is no watchdog; `AdlLoopWatchdogService` now exists.

---

_See also: [Single Issue Cycle](Workflow-Single-Issue-Cycle) · [Issue Triage](Workflow-Issue-Triage) · [Workflows](Workflows)_
