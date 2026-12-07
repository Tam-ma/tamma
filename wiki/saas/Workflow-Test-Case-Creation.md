# Workflow: Test Case Creation

| | |
|---|---|
| **Definition ID** | `test-case-creation` |
| **Class** | `TestCaseCreationWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TestCaseCreationWorkflow.cs` |
| **Started by** | [Single Issue Cycle](Workflow-Single-Issue-Cycle), waiting for completion: once for all tasks (`SingleIssueCycleWorkflow.cs:883`) and once per task whose kind is `test` (`SingleIssueCycleWorkflow.cs:1051`) |
| **Waits** | Inside the child [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision) |

Line references without a path point into the source file above.

## Purpose

Writes test cases for the task breakdown. It is a thin binding over [Document Lifecycle](Workflow-Document-Lifecycle) that produces a `test-spec` document. Each test case must point at a task that exists in the breakdown; the lifecycle's validator checks this and the repair loop fixes it. The validator also bounds the test spec at 48 KiB of compact JSON as it is stored (`TEST_SPEC_TOO_LARGE`, port of tamma-desktop #509), so its reviewers get it whole.

## Steps

1. **Read Inputs** (line 78). When `issueId` is empty it is derived as `repository#issueNumber`.
2. **Compute Re-Entry Position** (line 101) and **Read Position Stage** (line 113). Reads where an earlier `test-spec` for this issue stands.
3. **Fetch Accepted Ambiguity Assessment** (line 134). If the issue has an accepted ambiguity assessment, its score is passed on.
4. **Dispatch Document Lifecycle** (line 146) with:
   - `documentType = test-spec`
   - `producerRole = tester`, `producerAction = write-tests`
   - producer variables `tasksJson`, `contextIds`, `repository`, `branchName`
   - `feedbackVariableName = testTarget`
   - `validationContextJson` = the task ids from `tasksJson`
5. **Read Lifecycle Exit** (line 187). Accepted → the `testCases` array of the document. Anything else → `[]` and an error detail.
6. **Expose Output** (line 209).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `branchName` | string | Feature branch |
| `tasksJson` | string | Task breakdown |
| `contextIds` | string | Context ids from context gathering |
| `issueId` / `issueNumber` | string / int | Issue anchor |
| `tenantId` | string | Tenant scope |
| `acceptanceRulesJson` | string | Optional rules |

## Outputs

| Output | Description |
|--------|-------------|
| `testCasesJson` | Test cases, or `[]` when not accepted |
| `error` | Failure detail when not accepted |
| `status` | `completed` when accepted, else the lifecycle status |
| `outcome` | Lifecycle escalation outcome, if any |
| `documentId` | Accepted document id |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `tester` / `write-tests` |

## Events

None of its own; see [Document Lifecycle](Workflow-Document-Lifecycle#events).

## Known gaps

- The main call from Single Issue Cycle (`SingleIssueCycleWorkflow.cs:883`) passes no `issueNumber` or `issueId`. The anchor becomes `owner/repo#0`, shared by every issue in the repository, so the re-entry check can find another issue's accepted test spec and return it.
- The re-entry stage read in step 2 is not used; the lifecycle computes it again.
- Single Issue Cycle passes `conventions`, which this workflow does not read.

---

_See also: [TDD Cycle](Workflow-TDD-Cycle) · [Document Lifecycle](Workflow-Document-Lifecycle) · [Workflows](Workflows)_
