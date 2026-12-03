# Workflow: Testing Pipeline

| | |
|---|---|
| **Definition ID** | `testing-pipeline` (was `testing` on the old wiki) |
| **Class** | `TestingWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TestingWorkflow.cs` |
| **Started by** | [CI With Debug Retry](Workflow-CI-With-Debug-Retry) (`CiWithDebugRetryWorkflow.cs:112`), [TDD Cycle](Workflow-TDD-Cycle) (`TddWorkflow.cs:153`, `:235`, `:336`), [Debugging](Workflow-Debugging) (`DebuggingWorkflow.cs:577`, `:698`) and [Mentorship](Workflow-Mentorship) (`MentorshipWorkflow.cs:387`). All wait for completion. |
| **Waits** | `WaitForCIResultsActivity` until CI reports or 30 minutes pass |

Line references without a path point into the source file above.

## Purpose

Triggers CI on a branch, waits for the result, and runs the quality gate (coverage, lint, security). On major issues it asks an LLM for a fix, commits it and runs CI again, up to 3 attempts. Every failure ends in one escalation step with a reason.

## Steps

1. **Init Inputs** (line 115). Reads `Repository`, `Branch`, `SessionId`, `SkillLevel`, `tenantId`, `maxRetries`.
2. **Trigger CI** (line 152) → `TEST.CI_TRIGGERED.SUCCESS`.
   - Failed and the platform cannot dispatch CI → finish with `ciUnsupported = true`, `passed = false`, `escalated = false` (line 639). Callers route this to their own fallback.
   - Failed otherwise → escalate `ci-trigger-failed`.
3. **Wait For CI Results** (line 187). Timeout after 30 minutes → escalate `ci-timeout`.
4. **Evaluate Results** (line 227) with skill-level thresholds → `GATE.EVALUATED.SUCCESS`. Outcomes:
   - `AllPass` or `MinorIssues` → coverage, lint and security checks → quality report → `GATE.PASSED.SUCCESS` → pass outputs.
   - `Critical` → checks and report → escalate `critical-quality-failure`.
   - `MajorIssues` → auto-fix loop.
5. **Auto-fix loop.**
   - **Fix Attempts Remaining?** (line 295). No → escalate `retry-budget-exhausted`.
   - **Generate Fix** (line 302): [LLM Call](Workflow-LLM-Call) as `developer` / `implement-fix` with tools on.
   - **Commit Auto-Fix** (line 327). No changed files → `GATE.AUTOFIX_NOOP.FAILED` → escalate `autofix-no-op`.
   - Changed files → `GATE.AUTOFIX_COMMITTED.SUCCESS` → update code index → attempt + 1 → trigger CI again (line 407) → wait (line 428) → evaluate again (line 456), with the same outcomes as step 4.
6. **Escalation.** All escalation paths emit `GATE.ESCALATED.FAILED` (line 580) and finish with `passed = false`, `escalated = true` and the reason.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `Repository` | string | `owner/repo` |
| `Branch` | string | Branch to test |
| `SessionId` | Guid | Session |
| `SkillLevel` | int | Default 3; sets gate thresholds |
| `tenantId` | string | Tenant scope for the CI trigger and the CI wait |
| `maxRetries` | int | Optional; default 3 fix attempts. `1` turns the auto-fix off ([Debugging](Workflow-Debugging) does this; its fix is a runner run) |

## Outputs

| Output | Description |
|--------|-------------|
| `passed` | `true` only on a pass path |
| `qualityReport` | JSON quality report |
| `teachingFeedback` | Feedback text for the skill level |
| `escalated` | `true` on an escalation |
| `escalationReason` | `critical-quality-failure`, `retry-budget-exhausted`, `ci-timeout`, `ci-trigger-failed` or `autofix-no-op` |
| `ciUnsupported` | `true` when the platform cannot dispatch CI |
| `headSha` | The commit the CI run ran on, as the platform reports it through the poller or the CI webhook (empty when unknown). [Debugging](Workflow-Debugging) checks it is the fix commit |
| `ciConclusion` | The platform's own verdict for the run (`success`, `failure`, `cancelled`, ...). [Debugging](Workflow-Debugging) judges its fix and its regression test by it |

## Dispatches

| Child | When |
|-------|------|
| [LLM Call](Workflow-LLM-Call) | Each auto-fix attempt. Waits. |

## Events

`TEST.CI_TRIGGERED.SUCCESS/FAILED`, `TEST.RESULTS_RECEIVED.SUCCESS`, `TEST.CI_TIMED_OUT.FAILED`, `GATE.EVALUATED.SUCCESS`, `GATE.AUTOFIX_COMMITTED.SUCCESS`, `GATE.AUTOFIX_NOOP.FAILED`, `GATE.PASSED.SUCCESS`, `GATE.ESCALATED.FAILED` (`apps/tamma-elsa/src/Tamma.Activities/Testing/TestingEvents.cs:55`).

## Known gaps

- **The auto-fix commit cannot succeed.** `CommitFixActivity` posts to `/api/engine/commit-fix` (`apps/tamma-elsa/src/Tamma.Activities/Testing/CommitFixActivity.cs:145`), and the API maps no such route (`apps/tamma-elsa/src/Tamma.Api/Program.cs:3313`). Every `MajorIssues` result ends in `autofix-no-op`.
- `ConsecutivePassCount` is listed as an input in the class comment but is never read; it stays 0.
- [Mentorship](Workflow-Mentorship) sends no `Repository` or `Branch`.

---

_See also: [CI With Debug Retry](Workflow-CI-With-Debug-Retry) · [TDD Cycle](Workflow-TDD-Cycle) · [Workflows](Workflows)_
