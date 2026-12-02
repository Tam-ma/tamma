# Workflow: Single Issue Cycle

| | |
|---|---|
| **Definition ID** | `single-issue-cycle` |
| **Class** | `SingleIssueCycleWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/SingleIssueCycleWorkflow.cs` |
| **Started by** | [ADL Orchestrator](Workflow-ADL-Orchestrator), fire and forget (`DispatchCycleActivity`, `apps/tamma-elsa/src/Tamma.Activities/ADL/DispatchCycleActivity.cs:95`) |
| **Waits** | In its children; on the coding agent (`WaitForAgentRunActivity`, 30 minutes per task); on the merge webhook (`WaitForPRMergedActivity`, `Adl:PrMergeTimeoutMinutes`, default 720) |

Line references without a path point into the source file above.

## Purpose

Takes one work item from selection to deployment: context, plan, tasks, branch, draft PR, tests, code per task, CI, review, human merge gate, merge, close, deploy. Every failed step goes to one shared failure sink, so a run never ends silently.

## Steps

1. **Initialize Inputs** (line 125). `tenantId` must be a non-empty GUID, or the run throws (`TenantRunScope.Require`).
2. **Read Repo Conventions** (line 147) from the repository.
3. **Validate Work Item** (line 159). `Invalid` → notify and report error.
4. **Read Accepted Triage Decision** (line 182) for `repository#issueNumber`. **Resolve Issue Pre-Route** (line 201) uses it, else the work item's type and labels. Emits `ROUTE.ISSUE.PREROUTED`.
   - `question` → **Answer Question** (line 230, [Research](Workflow-Research)) → post the answer as a comment → report → finish.
   - `needs-human` → notify and report needs-human → finish.
   - anything else → the plan path.
5. **CYCLE.STARTED**, then **Gather Context** (line 308, [Context Gathering](Workflow-Context-Gathering)).
6. **Generate Plan** (line 341, [Plan Generation](Workflow-Plan-Generation)), then **Review Plan** (line 374, [Plan Review](Workflow-Plan-Review)).
   - `approved` → step 7.
   - `defer` / `split` → [Create Issues](Workflow-Create-Issues) and report (see gaps).
   - `needsModification` → regenerate the plan, at most 3 times (line 1319).
   - otherwise → needs-human.
7. **Create Tasks** (line 468, [Task Creation](Workflow-Task-Creation)), then **Review Tasks** (line 497, [Task Review](Workflow-Task-Review)). `needsChanges` → create tasks again, at most 3 times (line 1329).
8. **Create Branch** (line 547, [Branch Creation](Workflow-Branch-Creation)). Failure → notify and report error.
9. **Create PR** (line 610, [Pull Request](Workflow-Pull-Request)) as a draft. No PR number → failure sink.
10. **Create Test Cases** (line 651, [Test Case Creation](Workflow-Test-Case-Creation)).
11. **Task loop.** **Compute Task Resume Index** (line 700) finds where to restart after a crash; if Git and the events disagree, the run fails. For each task, by its kind (`apps/tamma-elsa/src/Tamma.Core/Documents/Types/PlanRouting.cs:116`):
    - `code`, `infra`, `chore` → **TDD for Task** (line 960). Starts a coding agent run (`claude-code`) and suspends until its result or a 30-minute timeout. A failed run → [TDD With Debug Retry](Workflow-TDD-With-Debug-Retry) (line 1447). Not fixed, timed out, or not dispatched → failure sink.
    - `test` → [Test Case Creation](Workflow-Test-Case-Creation) (line 819).
    - `investigation` → [Research](Workflow-Research) (line 856).
    - `design` → [Design Proposal](Workflow-Design-Proposal) (line 893).
    - `docs` → notify that a human must do it, and move on.
    - unknown → needs-human and failure sink.
12. **CI.** **Check CI Supported** (line 1522). Supported → [CI With Debug Retry](Workflow-CI-With-Debug-Retry) (line 1498); fail → failure sink. Unsupported (or the CI workflow says so) → record the skip and go on to human review.
13. **Dispatch Code Review** (line 1015, [Code Review](Workflow-Code-Review), fire and forget). **Mark PR Ready For Review** (line 1065), unless the platform cannot un-draft.
14. **Merge Approval Gate** (line 1116, [Merge Approval](Workflow-Merge-Approval)). Waits for the human decision.
    - `merge` → **Wait for PR Merged** (line 1184).
    - `reject` → notify and report `needsHuman`.
    - anything else → notify and report `error`.
15. **Merged** → **Close Issue** (line 1199) and **Deployment Pipeline** (line 1208, [Deployment Pipeline](Workflow-Deployment-Pipeline)), in parallel. Merge timeout → notify and report `needsHuman`.
16. Deploy succeeded → notify, **CYCLE.COMPLETED**, report success → finish. Deploy failed → failure sink.

**Failure sink** (line 1385): `CYCLE.STEP_FAILED` with the failed step, a `tamma-error` notification, report error, finish.

Progress notes are posted to the issue throughout with [Update Issue Status](Workflow-Update-Issue-Status), fire and forget.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `issueNumber` | int | Issue number |
| `workItemJson` | string | The selected work item |
| `botAssignee` | string | Default `tamma-bot` |
| `baseBranch` | string | Default `main` |
| `tenantId` | string | Required GUID |
| `requireProdApproval` | bool | Passed to the deployment pipeline |

## Outputs

None. The result is recorded by `ReportCycleResultActivity` (`CYCLE.RESULT.REPORT.*`) with reason `success`, `needsHuman`, `error`, `deferred` or `split`.

## Dispatches

All wait for completion unless noted.

| Child | Step |
|-------|------|
| [Research](Workflow-Research) | 4 (question), 11 (investigation task) |
| [Context Gathering](Workflow-Context-Gathering) | 5 |
| [Plan Generation](Workflow-Plan-Generation), [Plan Review](Workflow-Plan-Review) | 6 |
| [Create Issues](Workflow-Create-Issues) | 6 (defer / split) |
| [Task Creation](Workflow-Task-Creation), [Task Review](Workflow-Task-Review) | 7 |
| [Branch Creation](Workflow-Branch-Creation) | 8 |
| [Pull Request](Workflow-Pull-Request) | 9 |
| [Test Case Creation](Workflow-Test-Case-Creation) | 10, 11 (test task) |
| [Design Proposal](Workflow-Design-Proposal) | 11 (design task) |
| [TDD With Debug Retry](Workflow-TDD-With-Debug-Retry) | 11 (failed agent run) |
| [CI With Debug Retry](Workflow-CI-With-Debug-Retry) | 12 |
| [Code Review](Workflow-Code-Review) | 13, fire and forget |
| [Merge Approval](Workflow-Merge-Approval) | 14 |
| [Deployment Pipeline](Workflow-Deployment-Pipeline) | 15 |
| [Update Issue Status](Workflow-Update-Issue-Status) | Throughout, fire and forget |

## Events

`CYCLE.STARTED`, `CYCLE.COMPLETED`, `CYCLE.STEP_FAILED`, `ROUTE.ISSUE.PREROUTED`, `ROUTE.TASK.*` (per task), `CYCLE.RESULT.REPORT.*`, `CYCLE.WORKITEM.VALIDATE.*`, `CONTEXT.CONVENTIONS.READ.*`, `AGENT.EXECUTION.*`, `CYCLE.PR.MERGE.WAIT.*`, plus the children's events.

## Known gaps

- Plan review only returns `approved` or `needsHuman` (`Helpers/PlanBindingHelper.cs:84`). The defer, split and needs-modification branches cannot be reached, so [Create Issues](Workflow-Create-Issues) is never started.
- The task-review retry loop re-reviews the same tasks. See [Task Review](Workflow-Task-Review#known-gaps).
- The first [Test Case Creation](Workflow-Test-Case-Creation) call (line 651) passes no `issueNumber` or `issueId`, so its document anchor is `owner/repo#0`, shared by every issue in the repository.
- The [Code Review](Workflow-Code-Review) dispatch (line 1021) sends `repository`, but Code Review reads `repositoryUrl`. Code Review runs without a repository, and nothing reads its result.
- Every investigation or design task uses the issue-level anchor, so a second task of the same kind re-enters the first one's document. See [Research](Workflow-Research#known-gaps).
- Progress notes to the issue carry no `tenantId`. See [Update Issue Status](Workflow-Update-Issue-Status#known-gaps).
- `conventions` is passed to several children that ignore it.

---

_See also: [ADL Orchestrator](Workflow-ADL-Orchestrator) · [Merge Approval](Workflow-Merge-Approval) · [Workflows](Workflows)_
