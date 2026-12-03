# Workflow: Testing Pipeline

| | |
|---|---|
| **Definition ID** | `testing-pipeline` (was `testing` on the old wiki) |
| **Class** | `TestingWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TestingWorkflow.cs` |
| **Started by** | [CI With Debug Retry](Workflow-CI-With-Debug-Retry) (`CiWithDebugRetryWorkflow.cs:115`), [TDD Cycle](Workflow-TDD-Cycle) (`TddWorkflow.cs:160`, `:246`, `:349`), [Debugging](Workflow-Debugging) (`DebuggingWorkflow.cs:686`, `:839`) and [Mentorship](Workflow-Mentorship) (`MentorshipWorkflow.cs:468`, `:486`). All wait for completion. |
| **Waits** | `WaitForCIResultsActivity` until CI reports or 30 minutes pass; `WaitForAgentRunActivity` while the auto-fix runs in the customer's runner (30 minutes) |

Line references without a path point into the source file above.

## Purpose

Triggers CI on a branch, waits for the result, and runs the quality gate. CI's own conclusion is the baseline. Coverage, lint and security are judged only when CI reported them. On major issues a runner run fixes them, commits and pushes to the PR branch, and CI runs again on that commit, up to 3 attempts. Every failure ends in one escalation step with a reason.

## Steps

1. **Init Inputs** (line 140). Reads `Repository`, `Branch`, `SessionId`, `SkillLevel`, `tenantId`, `maxRetries`, `issueNumber` and `storyId`.
2. **Trigger CI** (line 181) → **CI Trigger Succeeded?** (line 199).
   - Succeeded → `TEST.CI_TRIGGERED.SUCCESS` → wait. The event is written only after the trigger succeeded.
   - Failed and the platform cannot dispatch CI → finish with `ciUnsupported = true`, `passed = false`, `escalated = false` (line 752). Callers route this to their own fallback.
   - Failed otherwise → `TEST.CI_TRIGGERED.FAILED` → escalate `ci-trigger-failed`.
3. **Wait For CI Results** (line 217). Timeout after 30 minutes → escalate `ci-timeout`.
4. **Evaluate Results** (line 257) with skill-level thresholds → `GATE.EVALUATED.SUCCESS` (it lists what CI did not report). Outcomes:
   - `AllPass` or `MinorIssues` → coverage, lint and security checks → quality report → **Quality Report Passed?** (line 648). Yes → `GATE.PASSED.SUCCESS` → pass outputs. No → `GATE.FAILED.FAILED` → finish with `passed = false`, `escalated = false`, `escalationReason = quality-gate-failed`.
   - `Critical` (CI failed, or a critical finding) → checks and report → escalate `critical-quality-failure`.
   - `MajorIssues` → auto-fix loop.
5. **Auto-fix loop.**
   - **Fix Attempts Remaining?** (line 325). No → escalate `retry-budget-exhausted`.
   - **Repository And Branch Given?** (line 332). No → `GATE.AUTOFIX_REJECTED.FAILED` → escalate `no-branch`.
   - **Tenant Given?** (line 337). No → `GATE.AUTOFIX_REJECTED.FAILED` → escalate `no-tenant`. The fix run needs the tenant scope.
   - Repositories given as a URL are sent to the runner as `owner/repo`.
   - **Apply Auto-Fix** (line 352): a runner run (`developer` / `implement-fix`, task `fix`, plan kind `quality-fix`) on the PR branch. The plan lists the issues CI reported and the checklist. The runner commits and pushes; nothing is edited in the API.
   - **Read Auto-Fix Run** (line 395) with `DebugFixRun.EvaluateQualityFix`, shared with [Debugging](Workflow-Debugging). The fix is accepted only when the run finished, committed changed files, and wrote a `.tamma/report.json` that says fixed, lists no masking (skipped or weakened tests, lint-disable comments, coverage exclusions) and has evidence for every check. `fix_issues` and `rerun_checks` must have run with a command. Anything else → `GATE.AUTOFIX_REJECTED.FAILED` → escalate with the reason (`fix-run-failed`, `fix-no-commit`, `fix-no-changed-files`, `fix-receipt-missing`, `fix-not-fixed`, `fix-masks-symptom`, `fix-evidence-missing`). An auto-fix with no commit is never a pass.
   - Accepted → `GATE.AUTOFIX_COMMITTED.SUCCESS` (with the commit) → update code index → attempt + 1 → trigger CI again (line 446) → `TEST.CI_TRIGGERED.SUCCESS` after it succeeded → wait.
   - **CI Ran On The Fix Commit?** (line 510). CI's `headSha` must equal the fix commit. Another or an unknown commit → escalate `ci-sha-mismatch`. Otherwise evaluate again, with the same outcomes as step 4.
6. **Escalation.** All escalation paths emit `GATE.ESCALATED.FAILED` (line 691) and finish with `passed = false`, `escalated = true` and the reason.

Every step with more than one way in goes through a first-branch join (`FlowJoins.WaitAny`, line 966), so an escalation or gate-failed step runs whichever path reaches it.

## Numbers CI did not report

The CI wait is usually resumed by the API's `CiCompletionPollerService`, which sends only the run's conclusion and head commit. Coverage, lint counts and the security scan are then **not reported**: they are null, never 0.

- A check with no number passes (`Reported = false`) and says "not reported by CI". It never fails the gate.
- The score is weighted over the parts that were reported (coverage 40%, lint 25%, security 25%, build 10%). A part that was not reported is left out.
- The quality report and `GATE.EVALUATED` list what was not reported (`NotReported`, `notReported`).
- A caller that has the numbers can send them on the resume (`CoveragePercentage`, `LintWarnings`, `LintErrors` on `/elsa/api/ci/waits/resume`). A reported number below the bar fails the gate.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `Repository` | string | `owner/repo` |
| `Branch` | string | Branch to test; the auto-fix commits here |
| `SessionId` | Guid | Session |
| `SkillLevel` | int | Default 3; sets gate thresholds |
| `tenantId` | string | Tenant scope for the CI trigger, the CI wait and the fix run |
| `maxRetries` | int | Optional; default 3 fix attempts. `1` turns the auto-fix off ([Debugging](Workflow-Debugging) and the TDD RED step do this) |
| `issueNumber` | int | Optional; the issue the fix run commits under ([CI With Debug Retry](Workflow-CI-With-Debug-Retry) sends it) |
| `storyId` | string | Optional; the issue number is taken from its tail (`adl-42` → 42) when `issueNumber` is not given ([TDD Cycle](Workflow-TDD-Cycle) sends it) |

## Outputs

| Output | Description |
|--------|-------------|
| `passed` | `true` only on a pass path |
| `qualityReport` | JSON quality report, with `NotReported` |
| `teachingFeedback` | Feedback text for the skill level |
| `escalated` | `true` on an escalation |
| `escalationReason` | `critical-quality-failure`, `retry-budget-exhausted`, `ci-timeout`, `ci-trigger-failed`, `quality-gate-failed` (not escalated), `no-branch`, `no-tenant`, `ci-sha-mismatch`, or an auto-fix rejection code (`fix-…`) |
| `ciUnsupported` | `true` when the platform cannot dispatch CI |
| `headSha` | The commit the CI run ran on, as the platform reports it through the poller or the CI webhook (empty when unknown) |
| `ciConclusion` | The platform's own verdict for the run (`success`, `failure`, `cancelled`, ...) |
| `fixCommitSha` | On a pass after an auto-fix: the accepted fix commit CI passed on |

## Dispatches

| Child | When |
|-------|------|
| Runner run (`WaitForAgentRunActivity`, task `fix`) | Each auto-fix attempt. Waits for the run's result. |

## Events

`TEST.CI_TRIGGERED.SUCCESS/FAILED`, `TEST.RESULTS_RECEIVED.SUCCESS`, `TEST.CI_TIMED_OUT.FAILED`, `GATE.EVALUATED.SUCCESS`, `GATE.AUTOFIX_COMMITTED.SUCCESS`, `GATE.AUTOFIX_REJECTED.FAILED`, `GATE.PASSED.SUCCESS`, `GATE.FAILED.FAILED`, `GATE.ESCALATED.FAILED` (`apps/tamma-elsa/src/Tamma.Activities/Testing/TestingEvents.cs:57`). The auto-fix events carry the commit (`commitSha`) and, when rejected, the reason and its detail.

## Known gaps

- The poller does not read coverage, lint or security from CI, so in practice those checks are not reported and the gate rests on CI's conclusion. Reading them needs a per-platform artifact or check-run reader.
- `ConsecutivePassCount` is listed as an input in the class comment but is never read; it stays 0.
- [Mentorship](Workflow-Mentorship) sends no `Repository` or `Branch`, so its auto-fix escalates `no-branch`.

---

_See also: [CI With Debug Retry](Workflow-CI-With-Debug-Retry) · [TDD Cycle](Workflow-TDD-Cycle) · [Debugging](Workflow-Debugging) · [Workflows](Workflows)_
