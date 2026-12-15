# Workflow: Test Plan Authoring

| | |
|---|---|
| **Definition ID** | `test-plan-authoring` |
| **Class** | `TestPlanAuthoringWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TestPlanAuthoringWorkflow.cs` |
| **Started by** | No in-repo caller |
| **Waits** | Inside the child [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision, 24 hours by default) |

Line references without a path point into the source file above.

## Purpose

Writes the test plan for an issue as a `test-plan` document: what testing covers, the risks ranked from most to least important, a strategy line per risk with the coverage it reaches, where the tests run, and when testing starts and ends. It is the strategy above the test cases that [Test Case Creation](Workflow-Test-Case-Creation) writes.

It uses the accepted acceptance criteria and findings for the issue when they exist. When acceptance criteria exist, each strategy line lists the criterion ids it tests (`acceptanceCriteriaRefs`). The plan is rejected if a line cites a criterion that does not exist or if a criterion is tested by no line; the lifecycle then asks the agent to fix the plan. There is one test plan per issue, so it uses the plain anchor `repository#issueNumber`.

## Steps

1. **Read Inputs** (line 118). The tenant must be a verified, non-empty id (`TenantRunScope.Require`).
2. **Inputs Valid?** (line 159). Without a verified tenant the run ends `failed` with **TEST_PLAN.AUTHORING.FAILED** before reading anything.
3. **Compute Re-Entry Position** (line 165) and **Read Position Stage** (line 177).
4. **Fresh Run?** (line 195). Only a fresh run emits **TEST_PLAN.AUTHORING.STARTED** (line 200). Both a fresh run and a re-entry then go through **Fetch Accepted Acceptance Criteria** (line 212), **Fetch Accepted Findings** (line 227) and **Fetch Accepted Ambiguity Assessment** (line 241), so a revision made after a crash is still checked against the criteria.
5. **Read Coverage Context** (line 256) sorts the criteria read into one of four cases (`Helpers/TestPlanBindingHelper.cs:74`):
   - criteria found and readable: **Coverage Checkable?** (line 277) goes straight to the dispatch;
   - no accepted criteria: **TEST_PLAN.AUTHORING.COVERAGE_CHECK_SKIPPED** (line 282) records why, then **No Criteria To Check?** (line 294) lets the plan be written from the issue alone;
   - the read failed, or the document was found but has no readable criteria: the skipped event is recorded, then the run ends `failed` with **TEST_PLAN.AUTHORING.FAILED**. No plan is written, so a plan is never accepted after a shape-only check.
6. **Dispatch Document Lifecycle** (line 300) with `documentType = test-plan`, `producerRole = tester`, `producerAction = plan-test-strategy`, producer variables `workItemJson`, `contextFindings` (acceptance criteria and findings) and `conventions`. Repair and revise notes go into `contextFindings`. `validationContextJson` is the accepted acceptance criteria (`Helpers/TestPlanBindingHelper.cs:48`). `parentDocumentId` is the acceptance criteria id, else the findings id, else empty (`Helpers/TestPlanBindingHelper.cs:115`). `decisionExpiryMinutes` bounds the accept decision.
7. **Read Lifecycle Exit** (line 344).
8. **Drafted?** (line 369) → **TEST_PLAN.AUTHORING.DRAFTED** (line 378). Then **Accepted?** (line 373) → **TEST_PLAN.AUTHORING.ACCEPTED** (line 393), else **TEST_PLAN.AUTHORING.FAILED** (line 406).
9. **Expose Output** (line 420).

The `plan-test-strategy` prompt runs with tools off (`enableTools: false`): the step only reads, and issue text reaches the prompt. Criterion ids are matched regardless of case (`ac-1` is `AC-1`).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Optional; also the lifecycle's decision session |
| `repository`, `issueNumber` | | Build the anchor |
| `issueId` | string | Optional anchor |
| `issueTitle` | string | Issue title |
| `workItemJson` | string | The work item |
| `conventions` | string | Project conventions |
| `tenantId` | string | Required; a verified, non-empty tenant id |
| `acceptanceRulesJson` | string | Optional rules |
| `decisionExpiryMinutes` | int | Optional; how long the accept decision may wait. A number, a numeric string or a JSON number (`30.0` included); a fraction is cut to whole minutes. A missing, zero or negative value means 1440 (24 hours). When it runs out the plan ends `decision-expired`. |

## Outputs

| Output | Description |
|--------|-------------|
| `sessionId` | Session id |
| `status` | `completed` when accepted; `failed` when the tenant is missing or the criteria cannot be read; else the lifecycle status |
| `outcome` | Lifecycle escalation outcome, if any (for example `decision-expired`) |
| `documentId` | Document id |
| `parentDocumentId` | Acceptance criteria or findings id used as parent |
| `testPlanJson` | The plan |
| `error` | Failure detail |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `tester` / `plan-test-strategy` |

## Events

`TEST_PLAN.AUTHORING.STARTED`, `TEST_PLAN.AUTHORING.COVERAGE_CHECK_SKIPPED` (the detail says why), `TEST_PLAN.AUTHORING.DRAFTED`, `TEST_PLAN.AUTHORING.ACCEPTED`, `TEST_PLAN.AUTHORING.FAILED` (an error event), plus the lifecycle's `DOCUMENT.*` events.

## Known gaps

- Nothing in the repo starts it.
- No workflow reads the accepted plan yet. [Test Case Creation](Workflow-Test-Case-Creation) still reads the task plan, not the test plan; an accepted test plan can be read for the issue through the same accepted-document read it uses.
- The issue's implementation plan is not read: the two plan workflows store theirs under their own ids, so a read by the issue alone is not reliable.

---

_See also: [Acceptance Criteria Authoring](Workflow-Acceptance-Criteria-Authoring) · [Test Case Creation](Workflow-Test-Case-Creation) · [Workflows](Workflows)_
