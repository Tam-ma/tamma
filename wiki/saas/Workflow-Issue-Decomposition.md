# Workflow: Issue Decomposition

| | |
|---|---|
| **Definition ID** | `issue-decomposition` |
| **Class** | `IssueDecompositionWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/IssueDecompositionWorkflow.cs` |
| **Started by** | [Triage Split](Workflow-Triage-Split), which passes existing findings and skips context gathering. Its output is also read by [Plan Generation](Workflow-Plan-Generation). |
| **Waits** | Inside the child [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision) |

Line references without a path point into the source file above.

## Purpose

Splits a large issue into an ordered set of sub-tasks, stored as a `decomposition` document. [Plan Generation](Workflow-Plan-Generation) folds the latest accepted decomposition into its prompt when one exists.

## Steps

1. **Read Inputs** (line 125).
2. **Compute Re-Entry Position** (line 148) and **Read Position Stage** (line 161), on `issueId` and document type `decomposition`.
3. **Fresh Run?** (line 180). A resumed run skips to step 5.
4. **Emit DECOMPOSITION.STARTED** (line 185), **Gather Context** (line 197, dispatches [Context Gathering](Workflow-Context-Gathering) and waits), **Store Context Result** (line 214), **Emit DECOMPOSITION.CONTEXT_GATHERED** (line 231).
5. **Fetch Accepted Ambiguity Assessment** (line 246). Passes its score on when found.
6. **Dispatch Document Lifecycle** (line 259) with `documentType = decomposition`, `producerRole = senior_developer`, `producerAction = decompose-issue`, producer variables `workItemJson` (given, or built from title and id), `findings` (the context summary) and an empty `conventions`.
7. **Read Lifecycle Exit** (line 297). Counts the sub-tasks.
8. Accepted → **Emit DECOMPOSITION.COMPLETED** (line 332), unless this run only re-entered an already accepted document. Not accepted → **Emit DECOMPOSITION.FAILED** (line 345).
9. **Expose Output** (line 358).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Optional session id |
| `issueId` | string | Anchor for the document store |
| `issueTitle` | string | Title, used when `workItemJson` is empty |
| `repository` | string | `owner/repo` |
| `issueNumber` | int | Issue number |
| `workItemJson` | string | Optional work item |
| `tenantId` | string | Tenant scope |
| `acceptanceRulesJson` | string | Optional rules |

## Outputs

| Output | Description |
|--------|-------------|
| `sessionId` | Session id |
| `status` | `completed` when accepted, else the lifecycle status |
| `decomposition` | The decomposition document JSON |
| `subtaskCount` | Number of sub-tasks |
| `contextIds` | Context ids from context gathering |
| `outcome` | Lifecycle escalation outcome, if any |
| `documentId` | Decomposition document id |

## Dispatches

| Child | When |
|-------|------|
| [Context Gathering](Workflow-Context-Gathering) | Fresh runs |
| [Document Lifecycle](Workflow-Document-Lifecycle) | Always; `senior_developer` / `decompose-issue` |

## Events

`DECOMPOSITION.STARTED`, `DECOMPOSITION.CONTEXT_GATHERED`, `DECOMPOSITION.COMPLETED`, `DECOMPOSITION.FAILED` (`apps/tamma-elsa/src/Tamma.Activities/Decomposition/DecompositionEvents.cs:41`), plus the lifecycle's `DOCUMENT.*` events.

## Known gaps

- Nothing in the repo starts it. Plan Generation only reads its result, so in a normal Single Issue Cycle run there is no decomposition to read.
- `decomposition` holds the document JSON even when not accepted; check `status`.

---

_See also: [Plan Generation](Workflow-Plan-Generation) · [Document Lifecycle](Workflow-Document-Lifecycle) · [Workflows](Workflows)_
