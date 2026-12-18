# Workflow: Research

| | |
|---|---|
| **Definition ID** | `research` |
| **Class** | `ResearchWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/ResearchWorkflow.cs` |
| **Started by** | [Single Issue Cycle](Workflow-Single-Issue-Cycle), waiting for completion: to answer a question issue (`SingleIssueCycleWorkflow.cs:246`) and for an `investigation` task (`SingleIssueCycleWorkflow.cs:1090`) |
| **Waits** | Inside the child [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision) |

Line references without a path point into the source file above.

## Purpose

Investigates an issue or topic and produces a `findings` document: ranked findings with a confidence score. It gathers context first, then hands the document to [Document Lifecycle](Workflow-Document-Lifecycle).

## Steps

1. **Read Inputs** (line 89).
2. **Compute Re-Entry Position** (line 111) and **Read Position Stage** (line 123), on `issueId` and document type `findings`.
3. **Fresh Run?** (line 141). A resumed run skips to step 6.
4. **Emit RESEARCH.STARTED** (line 146), **Gather Context** (line 157, dispatches [Context Gathering](Workflow-Context-Gathering) and waits), **Store Context Result** (line 170, keeps the summary and `contextIds`), **Emit RESEARCH.CONTEXT_GATHERED** (line 189).
5. The work item is `workItemJson` when given, else `{type: research, issueId, topic}` (line 372).
6. **Fetch Accepted Ambiguity Assessment** (line 203). Passes its score on when found.
7. **Dispatch Document Lifecycle** (line 215) with `documentType = findings`, `producerRole = product_owner`, `producerAction = research`, producer variables `workItemJson`, `findings` (the context summary) and an empty `conventions`.
8. **Read Lifecycle Exit** (line 249). Reads finding count and confidence from the document.
9. Accepted → **Emit RESEARCH.COMPLETED** (line 281), unless this run only re-entered an already accepted document. Not accepted → **Emit RESEARCH.FAILED** (line 294).
10. **Expose Output** (line 306).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Optional session id |
| `issueId` | string | Anchor for the document store |
| `topic` | string | Free-text topic |
| `repository` | string | `owner/repo` |
| `issueNumber` | int | Issue number |
| `workItemJson` | string | Optional work item; wins over `topic` |
| `tenantId` | string | Tenant scope |
| `acceptanceRulesJson` | string | Optional rules. From the tenant start route the server passes the tenant's own `findings` rules; a person can't set them |

## Outputs

| Output | Description |
|--------|-------------|
| `sessionId` | Session id |
| `status` | `completed` when accepted, else the lifecycle status |
| `report` | The findings document JSON |
| `findingCount` | Number of findings |
| `confidence` | Overall confidence |
| `contextIds` | Context ids from context gathering |
| `outcome` | Lifecycle escalation outcome, if any |
| `documentId` | Findings document id |

## Dispatches

| Child | When |
|-------|------|
| [Context Gathering](Workflow-Context-Gathering) | Fresh runs |
| [Document Lifecycle](Workflow-Document-Lifecycle) | Always; `product_owner` / `research` |

## Events

`RESEARCH.STARTED`, `RESEARCH.CONTEXT_GATHERED`, `RESEARCH.COMPLETED`, `RESEARCH.FAILED` (`apps/tamma-elsa/src/Tamma.Activities/Research/ResearchEvents.cs:44`), plus the lifecycle's `DOCUMENT.*` events.

## Known gaps

- Single Issue Cycle passes both the task (`topic`) and the issue's `workItemJson` (`SingleIssueCycleWorkflow.cs:1096`). Because `workItemJson` wins (line 373), the task text is dropped and the research covers the whole issue.
- Single Issue Cycle uses the anchor `repository#issueNumber` for every investigation task. The question path and every investigation task share it, so a second run on the same issue re-enters the first one's accepted findings instead of doing new research.
- `report` holds the document JSON even when the lifecycle did not accept it; check `status`.

---

_See also: [Context Gathering](Workflow-Context-Gathering) · [Document Lifecycle](Workflow-Document-Lifecycle) · [Workflows](Workflows)_
