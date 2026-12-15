# Workflow: Exploratory Test Charter

| | |
|---|---|
| **Definition ID** | `exploratory-charter` |
| **Class** | `ExploratoryCharterWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/ExploratoryCharterWorkflow.cs` |
| **Started by** | No in-repo caller |
| **Waits** | Inside the child [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision, 24 hours by default) |

Line references without a path point into the source file above.

## Purpose

Writes the charter for an exploratory testing session on an issue, as a `findings` document. The mission is the document's `topic`, the scope and time-box its `summary`, and each area to explore one entry in `findings`, citing what it rests on (a test-plan line, an acceptance criterion id, or a file, endpoint or screen named in the inputs). It uses the issue's accepted test plan and acceptance criteria when they exist.

**Charter only.** The cell runs with tools off because its template (`exploratory-test.md`) declares `enableTools: false`, so this workflow cannot run the session. The lifecycle also asks for tools off, but `llm-call` currently takes the template's setting instead. The prompt asks for the charter and forbids reporting results; every charter's summary says "Charter only: no session has been run." Running the session waits for Epic 42 (governed exploration tools).

Other workflows also produce `findings` for the issue, so this one keeps its document under its own anchor, `repository#issueNumber#exploratory-charter`. It reads the test plan, acceptance criteria and ambiguity assessment at the plain anchor.

## Steps

1. **Read Inputs** (line 108).
2. **Compute Re-Entry Position** (line 140, at the scoped anchor) and **Read Position Stage** (line 152).
3. **Fresh Run?** (line 170). A fresh run emits **EXPLORATORY.CHARTER.STARTED** (line 175), then **Fetch Accepted Test Plan** (line 187) and **Fetch Accepted Acceptance Criteria** (line 200).
4. **Fetch Accepted Ambiguity Assessment** (line 214).
5. **Dispatch Document Lifecycle** (line 226) with `documentType = findings`, `producerRole = tester`, `producerAction = exploratory-test`, producer variables `workItemJson`, `testTarget`, `contextFindings` (test plan and acceptance criteria) and `conventions`. Repair and revise notes go into `contextFindings`. `parentDocumentId` is the test plan id, else the acceptance criteria id, else empty. `decisionExpiryMinutes` bounds the accept decision.
6. **Read Lifecycle Exit** (line 268).
7. **Drafted?** (line 292) → **EXPLORATORY.CHARTER.DRAFTED** (line 301). Then **Accepted?** (line 296) → **EXPLORATORY.CHARTER.ACCEPTED** (line 316), else **EXPLORATORY.CHARTER.FAILED** (line 329).
8. **Expose Output** (line 343).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Optional; also the lifecycle's decision session |
| `repository`, `issueNumber` | | Build the anchor |
| `issueId` | string | Optional anchor |
| `issueTitle` | string | Issue title |
| `workItemJson` | string | The work item |
| `testTarget` | string | What to explore (an endpoint, a screen, a component) |
| `conventions` | string | Project conventions |
| `tenantId` | string | Tenant scope |
| `acceptanceRulesJson` | string | Optional rules |
| `decisionExpiryMinutes` | int | Optional; how long the accept decision may wait. A missing, zero or negative value means 1440 (24 hours). When it runs out the charter ends `decision-expired`. |

## Outputs

| Output | Description |
|--------|-------------|
| `sessionId` | Session id |
| `status` | `completed` when accepted, else the lifecycle status |
| `outcome` | Lifecycle escalation outcome, if any (for example `decision-expired`) |
| `documentId` | Document id |
| `parentDocumentId` | Test plan or acceptance criteria id used as parent |
| `charterJson` | The charter |
| `error` | Failure detail |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `tester` / `exploratory-test` |

## Events

`EXPLORATORY.CHARTER.STARTED`, `EXPLORATORY.CHARTER.DRAFTED`, `EXPLORATORY.CHARTER.ACCEPTED`, `EXPLORATORY.CHARTER.FAILED` (an error event), plus the lifecycle's `DOCUMENT.*` events.

## Known gaps

- Nothing in the repo starts it.
- The session is not run (see Purpose); there are no session findings to send to triage yet.
- Reviewed by the default single architect: `findings` has no type-specific acceptance row, and changing it would also change Research and Triage Context Gathering. Pass `acceptanceRulesJson` to choose a tester.

---

_See also: [Test Plan Authoring](Workflow-Test-Plan-Authoring) · [Acceptance Criteria Authoring](Workflow-Acceptance-Criteria-Authoring) · [Workflows](Workflows)_
