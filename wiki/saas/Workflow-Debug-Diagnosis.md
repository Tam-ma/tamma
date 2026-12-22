# Workflow: Debug Diagnosis

| | |
|---|---|
| **Definition ID** | `debug-diagnosis` |
| **Class** | `DebugDiagnosisWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DebugDiagnosisWorkflow.cs` |
| **Started by** | [Debugging](Workflow-Debugging) (`DebuggingWorkflow.cs:417`), waits for completion |
| **Waits** | Inside the child [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision) |

Line references without a path point into the source file above.

## Purpose

Finds the likely root cause of a failure. A senior developer produces a `diagnosis` document with ranked hypotheses. The graph has no branches: read inputs, re-entry check, dispatch, read exit, output.

## Steps

1. **Read Inputs** (line 86). The anchor is `issueId` when given, else `debug#{sessionId}`, else `debug#{storyId}` (line 239).
2. **Compute Re-Entry Position** (line 113), on the anchor and document type `diagnosis`.
3. **Fetch Accepted Ambiguity Assessment** (line 128).
4. **Dispatch Document Lifecycle** (line 140) with `documentType = diagnosis`, `producerRole = senior_developer`, `producerAction = debug-rootcause`. Producer variables: `errorContext`, `stackTrace` (test and reproduction context), `relevantCode`, `recentChanges` (git context, superseded diagnosis id), `previousAttempts` (what this session already tried), empty `conventions`. Repair and revise notes go into `errorContext`.
5. **Read Lifecycle Exit** (line 181). Accepted → the hypotheses in the old list format. `accepted` is true only when that list has usable hypotheses.
6. **Expose Output** (line 202).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId`, `storyId`, `issueId` | string | Anchor sources |
| `mode` | string | Debug mode; default `RuntimeError` |
| `errorContext` | string | Error messages |
| `codeContext` | string | Relevant code |
| `gitContext` | string | Recent git history |
| `testContext` | string | Test results |
| `reproductionContext` | string | Reproduction steps |
| `previousContext` | string | The attempts already made in this session; becomes the `previousAttempts` variable |
| `supersedesDocumentId` | string | Previous diagnosis id |
| `tenantId` | string | Tenant scope |
| `acceptanceRulesJson` | string | Optional rules |

## Outputs

| Output | Description |
|--------|-------------|
| `hypothesesJson` | Hypotheses, or `[]` |
| `accepted` | `true` when accepted with usable hypotheses |
| `status` | `completed` when accepted, else the lifecycle status |
| `outcome` | Lifecycle escalation outcome, if any |
| `diagnosisDocumentId` | Diagnosis document id |
| `failureReason` | Why it was not accepted |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `senior_developer` / `debug-rootcause` |

## Events

None of its own; see [Document Lifecycle](Workflow-Document-Lifecycle#events).

## Known gaps

- `mode` is read but not passed to the producer.

---

_See also: [Debugging](Workflow-Debugging) · [Document Lifecycle](Workflow-Document-Lifecycle) · [Workflows](Workflows)_
